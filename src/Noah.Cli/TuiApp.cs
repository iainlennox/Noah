using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Noah.Core.Diagnostics;
using Noah.Core.Engine;
using Noah.Core.Sessions;
using Noah.Sdk.Agent;
using Noah.Sdk.Context;
using Noah.Sdk.Json;
using Noah.Sdk.LLM;
using Noah.Sdk.Models;
using Noah.Sdk.Tools;
using Noah.Extensions.Builtin.Tasks;
using Noah.Extensions.BusinessCentral;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Noah.Cli;

/// <summary>
/// Interactive (TUI) mode: a compact fixed header, a scrolling conversation
/// region with labelled turns, and a persistent composer. The stream renderer
/// wraps at word boundaries and commits completed lines so long answers scroll
/// normally. Common Markdown structures are styled as they arrive and prose is
/// capped at a comfortable reading width. The composer shows contextual state
/// (Ready / Thinking / Running / Cancelled / Failed) and keyboard hints. Esc
/// cancels a running request; Ctrl+J inserts a newline.
/// </summary>
public sealed partial class TuiApp
{
    internal const string AgentSpeakerLabel = "Noah";

    private readonly Agent _agent;
    private readonly SessionFileStore? _store;
    private readonly object _consoleLock = new();
    private readonly DeltaRenderer _renderer;
    private readonly BottomInputArea _input;
    private readonly IReadOnlyList<BusinessCentralEnvironmentProfile> _businessCentralProfiles;
    private readonly string? _baseSystemOverride;
    private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();
    private RunState _state = RunState.Ready;
    private string? _runningTool;
    private string? _businessCentralWorkflowPhase;
    private string? _activeWorkflowTask;
    private bool _assistantStarted;
    private bool _streamedThisCall;
    private readonly Dictionary<int, string> _streamingToolNames = new();
    private readonly HashSet<int> _animatedToolCalls = new();
    private readonly List<StoredToolOutput> _toolOutputs = new();
    private int _nextToolOutputId;
    private bool _businessCentralPosture;
    private bool _businessCentralSkillOffered;
    private bool _resumedExistingSession;
    private BusinessCentralReviewPolicy? _businessCentralReviewPolicy;
    private bool _businessCentralReviewHookRegistered;
    private VsCodeConnectionResult _vsCodeConnection = new(
        VsCodeConnectionState.ExtensionUnavailable, "VS Code connection has not been checked.");
    private bool _interactive;
    private volatile bool _externalPrompt;

    private static readonly string[] Mascot =
    {
        "\u2584\u2584\u2584\u2584\u2584",
        "\u2588\u00ac \u00ac\u2588",
    };

    private static readonly string[] BusinessCentralMascot =
    {
        "⚙  BC ⚙",
        "╰─────╯",
    };

    // The cogs alternate tooth patterns while BC travels clockwise through the
    // two-row mark. Every frame is seven terminal cells wide so the header does
    // not jump while the agent is working.
    private static readonly string[] BusinessCentralBusyTop =
    {
        "⚙ BC  ✣", "✢  BC ⚙", "✤   BC✥", "✣     ✢",
        "⚙     ✤", "✥     ✣", "✢BC   ⚙", "✤ BC  ✥",
    };

    private static readonly string[] BusinessCentralBusyFace =
    {
        "╰─────╯", "╰─────╯", "╰─────╯", "╰───BC╯",
        "╰─BC──╯", "╰BC───╯", "╰─────╯", "╰─────╯",
    };

    // Braille spinner used for the mascot's eyes while the agent is working.
    private static readonly string[] MascotSpinner =
    {
        "\u280b", "\u2819", "\u2839", "\u2838",
        "\u283c", "\u2834", "\u2826", "\u2827",
    };

    private readonly RunClock _clock = new();
    private int _mascotFrame;
    private int _activityFrame;

    private enum RunState { Ready, Thinking, Running, Waiting, Cancelled, Failed }

    private sealed record StoredToolOutput(int Id, ToolResultInfo Result);

    private bool IsBusy => _state is RunState.Thinking or RunState.Running or RunState.Waiting;
    private bool IsActivelyWorking => _state is RunState.Thinking or RunState.Running;

    private readonly VsCodeBridge _vsCodeBridge;
    private readonly EditorLiveView _liveView;
    private readonly Dictionary<int, string> _streamingToolIds = new();
    private int _startedToolCalls;
    private bool _vsCodeOffered;
    private volatile bool _openingVsCode;

    public TuiApp(Agent agent, SessionFileStore? store)
        : this(agent, store, null, null)
    {
    }

    internal TuiApp(
        Agent agent,
        SessionFileStore? store,
        IReadOnlyList<BusinessCentralEnvironmentProfile>? businessCentralProfiles = null,
        VsCodeBridge? vsCodeBridge = null)
    {
        _agent = agent;
        _store = store;
        _vsCodeBridge = vsCodeBridge ?? new VsCodeBridge();
        _liveView = new EditorLiveView(_vsCodeBridge.HandshakeDirectory);
        _input = new BottomInputArea(_consoleLock);
        _renderer = new DeltaRenderer(_consoleLock, _input);
        _businessCentralProfiles = businessCentralProfiles ?? Array.Empty<BusinessCentralEnvironmentProfile>();
        _baseSystemOverride = _agent.Context.SystemOverride;
        if (_agent.Services.Get<Noah.Sdk.UI.IUserInterface>() is SpectreUserInterface spectreUi)
        {
            spectreUi.BeforePrompt = BeginExternalPrompt;
            spectreUi.AfterPrompt = EndExternalPrompt;
            spectreUi.ConfirmHandler = ConfirmFromComposerAsync;
            spectreUi.InputHandler = InputFromComposerAsync;
            spectreUi.SelectHandler = SelectFromComposerAsync;
            spectreUi.NotifyHandler = NotifyInComposerAsync;
        }
    }

    internal VsCodeConnectionResult VsCodeConnection => _vsCodeConnection;

    public async Task RunAsync(CancellationToken ct)
    {
        using var exitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await CheckVsCodeAsync(ct).ConfigureAwait(false);
        _interactive = _input.TryStart(BuildBannerLines);
        if (_interactive) RestoreWorkflowTasks();
        RestoreTaskRun();
        Console.TreatControlCAsInput = _interactive;
        try
        {
            if (!_interactive)
                foreach (var line in BuildBannerLines()) Console.WriteLine(line);
            else
                UpdateHint();

            using var subscription = _agent.Subscribe(OnEvent);

            using var animatorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var animator = Task.Run(() => AnimateAsync(animatorCts.Token), CancellationToken.None);
            var keyReader = _interactive
                ? Task.Run(() => ReadKeysAsync(exitCts.Token), CancellationToken.None)
                : null;

            try
            {
                if (_interactive)
                {
                    await ResolveStartupSessionAsync(ct).ConfigureAwait(false);
                    await OfferBusinessCentralSkillAsync(ct).ConfigureAwait(false);
                    await OfferVsCodeAsync(ct).ConfigureAwait(false);
                }
                AnnounceRestoredTaskRun();
                if (_agent.DamagedSessionPath is { } damaged)
                    _renderer.WriteLine($"{TerminalTheme.Amber}The saved conversation could not be read, so this is a new one. The old file was kept at {Escape(damaged)}{TerminalTheme.Reset}");

                while (!exitCts.IsCancellationRequested)
                {
                    var line = _interactive
                        ? await ReadSubmittedLineAsync(exitCts.Token).ConfigureAwait(false)
                        : ReadPlainLine();
                    if (line is null) break;

                    line = line.Trim();
                    if (line.Length == 0) continue;

                    if (_vsCodeConnection.State != VsCodeConnectionState.Connected && _vsCodeBridge.IsRunning)
                    {
                        var probe = await _vsCodeBridge.ConnectAsync(ct, _agent.WorkingDirectory).ConfigureAwait(false);
                        if (probe.State != _vsCodeConnection.State)
                        {
                            _vsCodeConnection = probe;
                            _input.RefreshBanner();
                        }
                    }

                    if (line.StartsWith('/'))
                    {
                        try { await RunSlashCommandAsync(line, ct); }
                        catch (TuiExitException) { break; }
                        continue;
                    }

                    await SubmitMessageAsync(line, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                _renderer.Stop();
                animatorCts.Cancel();
                try { await animator.ConfigureAwait(false); } catch { }
                if (keyReader is not null)
                {
                    exitCts.Cancel();
                    try { await keyReader.ConfigureAwait(false); } catch { }
                }
            }

            Persist();
        }
        finally
        {
            _liveView.Dispose();
            _input.Stop();
            Console.TreatControlCAsInput = false;
            _renderer.WriteLine($"{TerminalTheme.Muted}Finally. Bye.{TerminalTheme.Reset}");
        }
    }

    private async Task<string?> ReadSubmittedLineAsync(CancellationToken ct)
    {
        try
        {
            return await _lines.Reader.ReadAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (ChannelClosedException)
        {
            return null;
        }
    }

    private string? ReadPlainLine()
    {
        _renderer.WriteLine($"{TerminalTheme.Muted}{Escape(_agent.WorkingDirectory)}{TerminalTheme.Reset}");
        _renderer.Write($"{TerminalTheme.Mint}noah \u276f{TerminalTheme.Reset} ");
        return Console.ReadLine();
    }

    // ---- status + hints -------------------------------------------------

    private void SetState(RunState state, string? activity = null)
    {
        _state = state;
        if (state is RunState.Thinking or RunState.Running) _clock.Resume();
        if (activity is not null || state is RunState.Ready or RunState.Cancelled or RunState.Failed)
            _runningTool = activity;
        UpdateHint();
        // Rebuild the header so token usage and posture-dependent state remain current.
        _input.RefreshBanner();
    }

    private void UpdateHint()
    {
        if (!_input.Enabled) return;
        _input.SetHint(StatusText(), HintKeys());
    }

    private string StatusText() => _state switch
    {
        RunState.Thinking => WorkingStatus(TerminalTheme.Teal, _runningTool ?? "Thinking (this better be good)"),
        RunState.Running => WorkingStatus(TerminalTheme.Amber, _runningTool ?? "Working"),
        RunState.Waiting => $"{TerminalTheme.Amber}\u25d4{TerminalTheme.Reset} {TerminalTheme.Amber}Waiting for approval{TerminalTheme.Reset}",
        RunState.Cancelled => $"{TerminalTheme.Muted}\u25cc{TerminalTheme.Reset} {TerminalTheme.Muted}Cancelled (suit yourself){TerminalTheme.Reset}",
        RunState.Failed => $"{TerminalTheme.Error}\u2716{TerminalTheme.Reset} {TerminalTheme.Error}Failed{TerminalTheme.Reset}",
        _ => $"{TerminalTheme.Mint}\u25cf{TerminalTheme.Reset} {TerminalTheme.Mint}Ready (make it count){TerminalTheme.Reset}",
    };

    private string WorkingStatus(string color, string activity)
    {
        var spinner = MascotSpinner[Math.Abs(_activityFrame % MascotSpinner.Length)];
        return $"{color}{spinner} WORKING {ActivityBar(_activityFrame)} {Escape(activity)}{TerminalTheme.Reset}";
    }

    /// <summary>Returns a fixed-width indeterminate pulse bar for the persistent activity footer.</summary>
    internal static string ActivityBar(int frame, int width = 10)
    {
        width = Math.Max(3, width);
        var travel = width - 2;
        var cycle = Math.Max(1, travel * 2);
        var step = Math.Abs(frame % cycle);
        var position = step <= travel ? step : cycle - step;
        var cells = new string('\u2591', width).ToCharArray();
        cells[position] = '\u2588';
        cells[position + 1] = '\u2588';
        return $"[{new string(cells)}]";
    }

    internal static string GenerateSyncPrompt(string? activeFile)
    {
        return string.IsNullOrWhiteSpace(activeFile)
            ? "I have made changes in VS Code. Please inspect the workspace status/diff and check whether the project compiles."
            : $"I have updated '{activeFile}' in VS Code. Please inspect the changes and check whether they compile.";
    }

    private string HintKeys()
    {
        if (IsBusy)
            return $"{TerminalTheme.Teal}Esc{TerminalTheme.Reset} {TerminalTheme.Muted}cancel{TerminalTheme.Reset}";
        return $"{TerminalTheme.Teal}F5{TerminalTheme.Reset} {TerminalTheme.Muted}sync{TerminalTheme.Reset} "
             + $"{TerminalTheme.Muted}\u00b7{TerminalTheme.Reset} {TerminalTheme.Teal}/ commands{TerminalTheme.Reset} "
             + $"{TerminalTheme.Muted}\u00b7{TerminalTheme.Reset} {TerminalTheme.Teal}Enter{TerminalTheme.Reset} {TerminalTheme.Muted}send{TerminalTheme.Reset} "
             + $"{TerminalTheme.Muted}\u00b7{TerminalTheme.Reset} {TerminalTheme.Teal}Ctrl+J{TerminalTheme.Reset} {TerminalTheme.Muted}newline{TerminalTheme.Reset}";
    }

    // ---- agent events ---------------------------------------------------

    private void OnEvent(AgentEvent e)
    {
        switch (e.Kind)
        {
            case AgentEventKind.InitialPrompt when e.Text is not null:
                BeginTurn(e.Text);
                break;

            case AgentEventKind.ModelRequest:
                Persist(); // The steps finished so far survive a crash or a closed window.
                _renderer.Stop();
                _streamedThisCall = false;
                ForgetStreamedToolCalls();
                SetState(RunState.Thinking, ThinkingActivity());
                break;

            case AgentEventKind.ModelDelta when e.Text is not null:
                if (_runningTool != "Writing the response")
                    SetState(RunState.Thinking, "Writing the response");
                EnsureAssistant();
                _streamedThisCall = true;
                _renderer.Append(Escape(e.Text), thinking: false);
                break;

            case AgentEventKind.ModelReasoning when e.Text is not null:
                if (_businessCentralPosture) break;
                EnsureAssistant();
                _renderer.Append(Escape(e.Text), thinking: true);
                break;

            case AgentEventKind.ToolCallDelta when e.ToolCallDelta is not null:
                HandleToolCallDelta(e.ToolCallDelta);
                break;

            case AgentEventKind.ModelMessage when e.Text is not null:
                _renderer.Stop();
                EnsureAssistant();
                if (!_streamedThisCall && !string.IsNullOrWhiteSpace(e.Text))
                    _renderer.WriteAssistant(Escape(e.Text));
                _assistantStarted = false;
                break;

            case AgentEventKind.ToolCall when e.ToolCall is not null:
                _renderer.Stop();
                _assistantStarted = false;
                var activity = TuiActivity.ForTool(e.ToolCall);
                SetState(RunState.Running, activity.Display);
                WriteToolCall(e.ToolCall);
                if (IsCodeWritingTool(e.ToolCall.Name))
                    _renderer.BeginCodeActivity(e.ToolCall.ArgumentsJson);
                if (ShowsLiveEdits) _liveView.Started(_agent.WorkingDirectory, _startedToolCalls, e.ToolCall);
                _startedToolCalls++;
                break;

            case AgentEventKind.ToolResult when e.ToolResult is not null:
                WriteToolResult(e.ToolResult);
                _liveView.Finished(_agent.WorkingDirectory, e.ToolResult);
                // A reply that follows a tool without another model call has not been shown yet.
                _streamedThisCall = false;
                if (e.ToolResult.ToolName == TaskCompleteTool.Name && _taskRun is { } taskRun) ShowTaskPane(taskRun);
                SetState(RunState.Thinking, ThinkingActivity());
                break;

            case AgentEventKind.Compaction when e.Text is not null:
                _renderer.Stop();
                _renderer.WriteLine($"{TerminalTheme.Teal}\u29d6 {Escape(e.Text)}{TerminalTheme.Reset}");
                break;

            case AgentEventKind.Error when e.Text is not null:
                _renderer.Stop();
                ForgetStreamedToolCalls();
                SetState(IsCancellation(e.Text) ? RunState.Cancelled : RunState.Failed);
                var glyph = IsCancellation(e.Text) ? "\u25cc" : "\u2716";
                var color = IsCancellation(e.Text) ? TerminalTheme.Muted : TerminalTheme.Error;
                _renderer.WriteLine($"{color}{glyph} {Escape(e.Text)}{TerminalTheme.Reset}");
                break;

            case AgentEventKind.TurnStats when e.Text is not null:
                _renderer.Stop();
                _renderer.WriteLine($"{TerminalTheme.Muted}{Escape(e.Text)}{TerminalTheme.Reset}");
                break;

            case AgentEventKind.ProviderChunk when e.Text is not null:
                _renderer.WriteLine($"{TerminalTheme.Muted}{Escape(e.Text)}{TerminalTheme.Reset}");
                break;
        }
    }

    private static bool IsCancellation(string text)
        => text.Contains("cancel", StringComparison.OrdinalIgnoreCase);

    private void BeginTurn(string userText)
    {
        _renderer.Stop();
        _assistantStarted = false;
        _streamedThisCall = false;
        SetState(RunState.Thinking, _businessCentralPosture
            ? "Understanding the Business Central request"
            : "Understanding your request");
        _renderer.WriteLine(string.Empty);
        _renderer.WriteLine($"{TerminalTheme.Mint}{TerminalTheme.Bold}You{TerminalTheme.Reset}");
        WriteBody(userText);
    }

    private void EnsureAssistant()
    {
        if (_assistantStarted) return;
        _assistantStarted = true;
        _renderer.Stop();
        _renderer.BeginAssistant();
        _renderer.WriteLine(string.Empty);
        _renderer.WriteLine($"{TerminalTheme.Teal}{TerminalTheme.Bold}{AgentSpeakerLabel}{TerminalTheme.Reset}");
    }

    private void WriteBody(string text)
    {
        var width = WrapWidth();
        foreach (var line in TextLayout.Wrap(Escape(text), width))
            _renderer.WriteLine($"{TerminalTheme.Neutral}{line}{TerminalTheme.Reset}");
    }

    private void WriteToolCall(ToolCallInfo call)
    {
        var activity = TuiActivity.ForTool(call);
        var detail = string.IsNullOrWhiteSpace(activity.Detail)
            ? string.Empty
            : $" {TerminalTheme.Muted}\u00b7 {Escape(activity.Detail)}{TerminalTheme.Reset}";
        _renderer.WriteLine(
            $"{TerminalTheme.Amber}\u25b8 {Escape(activity.Label)}{TerminalTheme.Reset}{detail} " +
            $"{TerminalTheme.Muted}[{Escape(call.Name)}]{TerminalTheme.Reset}");
    }

    private static bool IsCodeWritingTool(string name)
        => name.Equals("fs_write", StringComparison.OrdinalIgnoreCase)
           || name.Equals("fs_edit", StringComparison.OrdinalIgnoreCase)
           || name.Equals("vscode_review", StringComparison.OrdinalIgnoreCase);

    private bool ShowsLiveEdits => _vsCodeConnection.State == VsCodeConnectionState.Connected;

    private void ForgetStreamedToolCalls()
    {
        _streamingToolNames.Clear();
        _streamingToolIds.Clear();
        _animatedToolCalls.Clear();
        _startedToolCalls = 0;
        _liveView.Reset(_agent.WorkingDirectory);
    }

    private void HandleToolCallDelta(ToolCallDeltaInfo delta)
    {
        // A new id in the same place means the reply was cut off and has started again.
        if (!string.IsNullOrEmpty(delta.Id))
        {
            if (_streamingToolIds.TryGetValue(delta.Index, out var id) && id != delta.Id) ForgetStreamedToolCalls();
            _streamingToolIds[delta.Index] = delta.Id;
        }
        _streamingToolNames.TryGetValue(delta.Index, out var name);
        if (!string.IsNullOrEmpty(delta.NameDelta)) name += delta.NameDelta;
        name ??= string.Empty;
        _streamingToolNames[delta.Index] = name;
        if (!IsCodeWritingTool(name)) return;

        if (_animatedToolCalls.Add(delta.Index))
        {
            _assistantStarted = false;
            var activity = name.Equals("fs_write", StringComparison.OrdinalIgnoreCase)
                ? "Writing a project file"
                : name.Equals("fs_edit", StringComparison.OrdinalIgnoreCase)
                ? "Editing a project file"
                : name.Equals("vscode_review", StringComparison.OrdinalIgnoreCase)
                    ? "Preparing a change for your review"
                    : "Preparing a code change";
            SetState(RunState.Running, activity);
        }
        _renderer.AppendCodeActivity(delta.ArgumentsDelta ?? name);
        if (ShowsLiveEdits) _liveView.Append(_agent.WorkingDirectory, delta.Index, name, delta.ArgumentsDelta);
    }

    private void WriteToolResult(ToolResultInfo result)
    {
        var outputId = ++_nextToolOutputId;
        _toolOutputs.Add(new StoredToolOutput(outputId, result));
        if (_toolOutputs.Count > 100) _toolOutputs.RemoveAt(0);

        var color = result.IsError ? TerminalTheme.Error : TerminalTheme.Mint;
        var glyph = result.IsError ? "\u2716" : "\u2713";
        string text;
        if (!result.IsError && result.ToolName == "al_workflow")
        {
            text = UpdateWorkflowTasks(result.Text);
        }
        else if (result.IsError)
        {
            text = Shorten(Escape(result.Text).Replace('\n', ' ').Replace("\r", string.Empty), 160);
        }
        else
        {
            var symbolSummary = result.ToolName == "al_symbolsearch"
                ? TuiActivity.SymbolSearchResult(result.Text)
                : null;
            // A read starts with the file and the lines it covers.
            var readSummary = result.ToolName == "fs_read" ? Escape(Shorten(result.Text.Split('\n')[0], 160)) : null;
            var references = ToolResultReferences(result.Text);
            text = symbolSummary
                ?? readSummary
                ?? (references.Count == 0
                    ? "output hidden"
                    : string.Join($" {TerminalTheme.Muted}\u00b7{TerminalTheme.Reset} ", references.Select(Escape)));
        }

        _renderer.WriteLine(
            $"{TerminalTheme.Muted}\u2190{TerminalTheme.Reset} {color}{glyph}{TerminalTheme.Reset} " +
            $"{TerminalTheme.Muted}{text}{TerminalTheme.Reset} " +
            $"{TerminalTheme.Teal}[/details {outputId}]{TerminalTheme.Reset}");
    }

    internal static IReadOnlyList<string> ToolResultReferences(string text)
    {
        const string referencePattern = "(?:https?|file)://[^\\s\\\"'<>]+|(?:[A-Za-z]:[\\\\/]|(?<![\\w.<)-])/)[^\\s\\\"'<>]+";
        var references = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string candidate)
        {
            candidate = candidate.Trim().TrimEnd(',', '.', ';', ':', ')', ']', '}');
            if (candidate.Length > 0 && seen.Add(candidate)) references.Add(candidate);
        }

        static bool IsReference(string value)
            => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "file"
               || Path.IsPathFullyQualified(value)
               || (value.Length > 2 && char.IsAsciiLetter(value[0]) && value[1] == ':'
                   && value[2] is '\\' or '/');

        void Visit(JsonElement element, bool referenceProperty = false)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        var name = property.Name;
                        var isReferenceProperty = name.Contains("path", StringComparison.OrdinalIgnoreCase)
                                                  || name.Contains("url", StringComparison.OrdinalIgnoreCase)
                                                  || name.Contains("uri", StringComparison.OrdinalIgnoreCase)
                                                  || name.Contains("file", StringComparison.OrdinalIgnoreCase)
                                                  || name.Contains("directory", StringComparison.OrdinalIgnoreCase)
                                                  || name.Equals("cwd", StringComparison.OrdinalIgnoreCase)
                                                  || name.Equals("project", StringComparison.OrdinalIgnoreCase);
                        Visit(property.Value, isReferenceProperty);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray()) Visit(item, referenceProperty);
                    break;
                case JsonValueKind.String:
                    var value = element.GetString();
                    if (string.IsNullOrWhiteSpace(value)) break;
                    if (referenceProperty || IsReference(value)) Add(value);
                    foreach (Match match in Regex.Matches(value, referencePattern)) Add(match.Value);
                    break;
            }
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            Visit(document.RootElement);
        }
        catch (JsonException)
        {
            foreach (Match match in Regex.Matches(text, referencePattern))
                Add(match.Value);
        }

        return references;
    }

    private string UpdateWorkflowTasks(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("tasks", out var tasks))
                return "workflow updated";

            var items = tasks.EnumerateArray()
                .Select(task => new TaskPaneItem(
                    task.GetProperty("number").GetInt32(),
                    Escape(task.GetProperty("title").GetString() ?? string.Empty),
                    task.GetProperty("status").GetString() ?? "pending",
                    Time: task.TryGetProperty("seconds", out var seconds) && seconds.ValueKind == JsonValueKind.Number
                        ? FormatDuration(TimeSpan.FromSeconds(seconds.GetDouble()))
                        : null))
                .ToArray();
            _input.SetTasks(items);

            var phase = document.RootElement.TryGetProperty("phase", out var phaseElement)
                ? phaseElement.GetString()
                : null;
            _businessCentralWorkflowPhase = phase;
            _activeWorkflowTask = items.FirstOrDefault(task => task.Status == "in_progress")?.Title;
            if (items.Length == 0)
                return (phase is null ? "workflow updated" : $"workflow · {phase}") + WorkflowCommit(document.RootElement);

            var complete = items.Count(task => task.Status == "complete");
            var active = items.FirstOrDefault(task => task.Status == "in_progress");
            var progress = active is null ? $"{complete}/{items.Length} complete" : $"task {active.Number} in progress";
            return $"workflow · {progress}{WorkflowCommit(document.RootElement)}";
        }
        catch (JsonException)
        {
            return "workflow updated";
        }
    }

    private static string WorkflowCommit(JsonElement workflow)
    {
        if (!workflow.TryGetProperty("commit", out var commit) || commit.ValueKind != JsonValueKind.Object) return string.Empty;
        return commit.TryGetProperty("revision", out var revision)
            ? $" · committed as {revision.GetString()}"
            : commit.TryGetProperty("message", out var message)
                ? $" · {Shorten(Escape(message.GetString() ?? string.Empty).Replace('\n', ' '), 160)}" : string.Empty;
    }

    private string ThinkingActivity()
    {
        if (!_businessCentralPosture) return "Thinking through the next step";
        return BusinessCentralThinkingActivity(
            _businessCentralWorkflowPhase, _activeWorkflowTask);
    }

    internal static string BusinessCentralThinkingActivity(string? phase, string? activeTask)
        => phase switch
        {
            "clarifying" => "Analyzing requirements for the specification",
            "awaiting-confirmation" => "Preparing the specification for review",
            "confirmed" => "Planning the implementation",
            "awaiting-plan-confirmation" => "Preparing the implementation plan for review",
            "implementing" when !string.IsNullOrWhiteSpace(activeTask)
                => $"Implementing · {activeTask}",
            "implementing" => "Implementing the extension",
            "complete" => "Summarizing the completed implementation",
            "abandoned" => "Preparing the replacement workflow",
            _ => "Analyzing the Business Central project",
        };

    private void RestoreWorkflowTasks()
    {
        try
        {
            var stateFile = Path.Combine(_agent.WorkingDirectory, ".noah", "business-central-workflow.json");
            if (!File.Exists(stateFile))
            {
                var legacyState = Path.Combine(_agent.WorkingDirectory, ".irl", "business-central-workflow.json");
                if (File.Exists(legacyState)) stateFile = legacyState;
            }
            if (File.Exists(stateFile)) UpdateWorkflowTasks(File.ReadAllText(stateFile));
        }
        catch (IOException)
        {
            // A stale or temporarily unavailable workflow file must not prevent the TUI from starting.
        }
        catch (UnauthorizedAccessException)
        {
            // The workflow pane is optional; ordinary conversation remains available.
        }
    }

    private static string Shorten(string value, int maxLength = 180)
        => value.Length <= maxLength ? value : value[..maxLength] + "\u2026";

    private static string Escape(string value) => value.Replace("\u001b", string.Empty);

    private async Task ReadKeysAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_externalPrompt)
                {
                    await Task.Delay(15, ct).ConfigureAwait(false);
                    continue;
                }
                if (!Console.KeyAvailable)
                {
                    await Task.Delay(15, ct).ConfigureAwait(false);
                    continue;
                }

                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Escape && !_input.CompletionOpen)
                {
                    if (_agent.IsBusy) _agent.CancelCurrent();
                    continue;
                }
                if (key.Key == ConsoleKey.F5 && !_input.CompletionOpen && !_agent.IsBusy)
                {
                    var syncPrompt = GenerateSyncPrompt(activeFile: null);
                    _lines.Writer.TryWrite(syncPrompt);
                    continue;
                }
                if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.C)
                {
                    if (_agent.IsBusy) _agent.CancelCurrent();
                    else _lines.Writer.TryComplete();
                    continue;
                }
                if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.D)
                {
                    if (_input.Text.Length == 0) _lines.Writer.TryComplete();
                    continue;
                }
                if (key.Key == ConsoleKey.PageUp)
                {
                    _input.PageTranscriptUp();
                    continue;
                }
                if (key.Key == ConsoleKey.PageDown)
                {
                    _input.PageTranscriptDown();
                    continue;
                }
                if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.Home)
                {
                    _input.GoToTranscriptStart();
                    continue;
                }
                if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.End)
                {
                    _input.GoToTranscriptEnd();
                    continue;
                }

                if (_input.HandleKey(key, out var submitted) && submitted is not null)
                    _lines.Writer.TryWrite(submitted);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (InvalidOperationException)
            {
                // Console input went away (piped/closed); stop reading.
                break;
            }
        }

        _lines.Writer.TryComplete();
    }

    private void BeginExternalPrompt()
    {
        _externalPrompt = true;
        _renderer.Stop();
        _input.Stop();
    }

    private void EndExternalPrompt()
    {
        if (_interactive) _input.TryStart(BuildBannerLines);
        UpdateHint();
        _externalPrompt = false;
    }

    private async Task AnimateAsync(CancellationToken ct)
    {
        const string blockFrames = "\u258f\u258e\u258d\u258c\u258b\u258a\u2589\u2588";
        var frame = 0;
        var mascotAnimating = false;
        var activityAnimating = false;
        var lastProbe = DateTime.UtcNow;
        var lastSignalCheck = DateTime.UtcNow;
        var shownRunningTime = string.Empty;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var isStreaming = _renderer.HasPendingStream;
                var cursorIndex = isStreaming ? frame / 3 : frame;
                _renderer.Tick(blockFrames[cursorIndex % blockFrames.Length]);
                _input.EnsureLayout();

                if (!_agent.IsBusy && !_externalPrompt && (DateTime.UtcNow - lastSignalCheck) > TimeSpan.FromMilliseconds(250))
                {
                    lastSignalCheck = DateTime.UtcNow;
                    var signals = _vsCodeBridge.PollChangeSignals(_agent.WorkingDirectory);
                    if (signals.Count > 0)
                    {
                        var lastSignal = signals[^1];
                        var prompt = GenerateSyncPrompt(lastSignal.ActiveFile);
                        _lines.Writer.TryWrite(prompt);
                    }
                }

                if (!_openingVsCode && _vsCodeConnection.State != VsCodeConnectionState.Connected
                    && (DateTime.UtcNow - lastProbe) > TimeSpan.FromSeconds(3))
                {
                    lastProbe = DateTime.UtcNow;
                    if (_vsCodeBridge.IsRunning)
                    {
                        var probe = await _vsCodeBridge.ConnectAsync(ct, _agent.WorkingDirectory).ConfigureAwait(false);
                        if (probe.State != _vsCodeConnection.State)
                        {
                            _vsCodeConnection = probe;
                            _input.RefreshBanner();
                            if (probe.State == VsCodeConnectionState.Connected)
                            {
                                _renderer.WriteLine($"{TerminalTheme.Mint}\u2713 {Escape(probe.Message)}{TerminalTheme.Reset}");
                            }
                        }
                    }
                }

                // Keeps the clock moving while nothing else redraws the header.
                if (!_externalPrompt && RunningTime() is var runningTime && runningTime != shownRunningTime)
                {
                    shownRunningTime = runningTime;
                    _input.AnimateBanner();
                }

                if (!isStreaming || frame % 3 == 0)
                {
                    if (IsBusy && MascotEnabled(SafeWidth()))
                    {
                        _mascotFrame++;
                        _input.AnimateBanner();
                        mascotAnimating = true;
                    }
                    else if (mascotAnimating)
                    {
                        mascotAnimating = false;
                        _input.AnimateBanner();
                    }

                    if (IsActivelyWorking)
                    {
                        _activityFrame = isStreaming ? frame / 3 : frame;
                        _input.AnimateHint(StatusText(), HintKeys());
                        activityAnimating = true;
                    }
                    else if (activityAnimating)
                    {
                        activityAnimating = false;
                        UpdateHint();
                    }
                }

                frame++;
                var delay = _renderer.HasPendingStream ? 25 : 90;
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // ---- header ---------------------------------------------------------

    /// <summary>
    /// Builds the compact header (identity + active model, optional consultant
    /// profile + model, directory + permission mode, VS Code review state, divider).
    /// Rendered to strings so the exact row count is
    /// known before the fixed top region is reserved. The pixel mascot is an
    /// decoration, dropped on narrow terminals or when
    /// <c>NOAH_MASCOT=0</c> (or legacy <c>IRL_MASCOT=0</c>).
    /// </summary>
    private IReadOnlyList<string> BuildBannerLines()
    {
        var width = Math.Max(1, SafeWidth());
        var contentWidth = Math.Max(1, width - 1);
        var lines = new List<string>(5);

        var useMascot = MascotEnabled(width);
        var (mascotTop, mascotFace, mascotColor) = MascotGlyphs(
            _businessCentralPosture, IsBusy, _mascotFrame);
        var prefix = useMascot ? $"{mascotColor}{mascotTop}{TerminalTheme.Reset}  " : string.Empty;
        var prefix2 = useMascot ? $"{mascotColor}{mascotFace}{TerminalTheme.Reset}  " : string.Empty;
        var prefixWidth = useMascot ? TextLayout.VisibleWidth(mascotTop) + 2 : 0;

        var (usage, usagePlain) = UsageText();
        var modelBudget = contentWidth - prefixWidth - 6 - (usagePlain.Length == 0 ? 0 : usagePlain.Length + 2);
        if (modelBudget < 8)
        {
            usage = string.Empty;
            usagePlain = string.Empty;
            modelBudget = contentWidth - prefixWidth - 6;
        }
        var model = TextLayout.Truncate(_agent.Model, Math.Max(1, modelBudget));
        var identityWidth = prefixWidth + 6 + TextLayout.VisibleWidth(model);
        var identityGap = contentWidth - identityWidth - usagePlain.Length;
        if (usagePlain.Length > 0 && identityGap < 1)
        {
            usage = string.Empty;
            identityGap = contentWidth - identityWidth;
        }
        if (identityGap < 1) identityGap = 1;
        lines.Add(Fit($"{prefix}{TerminalTheme.Bold}{TerminalTheme.Mint}Noah{TerminalTheme.Reset}  {TerminalTheme.Teal}{model}{TerminalTheme.Reset}{new string(' ', identityGap)}{usage}", contentWidth));

        var editorIndent = useMascot ? new string(' ', prefixWidth) : string.Empty;
        var consultant = ConsultantSummary(_agent.ConsultModel, _agent.ModelProfiles);
        if (consultant is not null)
        {
            lines.Add(Fit(
                $"{editorIndent}{TerminalTheme.Muted}consult {TerminalTheme.Reset}{TerminalTheme.Teal}{consultant}{TerminalTheme.Reset}",
                contentWidth));
        }

        var approvalsPlain = _agent.Guards.Enabled ? "Approvals: on (sandbox)" : "Approvals: off";
        var approvals = $"{TerminalTheme.Muted}Approvals: {TerminalTheme.Reset}{TerminalTheme.Mint}{(_agent.Guards.Enabled ? "on (sandbox)" : "off")}{TerminalTheme.Reset}";
        var directoryBudget = Math.Max(8, contentWidth - prefixWidth - approvalsPlain.Length - 2);
        var directory = TextLayout.ShortenPath(_agent.WorkingDirectory, directoryBudget);
        var gap = contentWidth - prefixWidth - TextLayout.VisibleWidth(directory) - approvalsPlain.Length;
        if (gap < 1) gap = 1;
        lines.Add(Fit($"{prefix2}{TerminalTheme.Teal}{directory}{TerminalTheme.Reset}{new string(' ', gap)}{approvals}", contentWidth));

        var editorGlyph = _vsCodeConnection.State switch
        {
            VsCodeConnectionState.Connected => "\u2713",
            VsCodeConnectionState.Connecting => "\u25d0",
            _ => "\u25cb",
        };
        var editor = $"{editorIndent}{VsCodeConnectionColor()}{editorGlyph} {Escape(_vsCodeConnection.Message)}{TerminalTheme.Reset}";
        var runningTime = RunningTime();
        var runningLabel = _clock.Stopped ? "Finished in " : "Running ";
        var runningGap = contentWidth - TextLayout.VisibleWidth(editor) - runningLabel.Length - runningTime.Length;
        if (runningGap > 0)
            editor += $"{new string(' ', runningGap)}{TerminalTheme.Muted}{runningLabel}{TerminalTheme.Reset}{TerminalTheme.Neutral}{runningTime}{TerminalTheme.Reset}";
        lines.Add(Fit(editor, contentWidth));

        lines.Add($"{TerminalTheme.Dim}{TerminalTheme.Muted}{new string('\u2500', contentWidth)}{TerminalTheme.Reset}");
        return lines;
    }

    internal static string? ConsultantSummary(
        string? consultantName,
        IReadOnlyList<ModelProfileInfo> profiles)
    {
        if (consultantName is null) return null;
        var profile = profiles.FirstOrDefault(
            item => string.Equals(item.Name, consultantName, StringComparison.OrdinalIgnoreCase));
        return profile is null || string.IsNullOrWhiteSpace(profile.Model)
            ? consultantName
            : $"{consultantName} ({profile.Model})";
    }

    /// <summary>Returns the general or Business Central mascot at the requested animation frame.</summary>
    internal static (string Top, string Face, string Color) MascotGlyphs(
        bool businessCentral,
        bool busy,
        int frame)
    {
        if (businessCentral)
        {
            if (!busy)
                return (BusinessCentralMascot[0], BusinessCentralMascot[1], TerminalTheme.Mint);

            var bcFrame = Math.Abs(frame % BusinessCentralBusyTop.Length);
            return (BusinessCentralBusyTop[bcFrame], BusinessCentralBusyFace[bcFrame], TerminalTheme.Amber);
        }

        if (!busy) return (Mascot[0], Mascot[1], TerminalTheme.Mint);

        var generalFrame = Math.Abs(frame % MascotSpinner.Length);
        var left = MascotSpinner[generalFrame];
        var right = MascotSpinner[(generalFrame + MascotSpinner.Length / 2) % MascotSpinner.Length];
        return ("\u2584\u2584\u2584\u2584\u2584", $"\u2588{left} {right}\u2588", TerminalTheme.Amber);
    }

    /// <summary>
    /// Token usage shown at the right of the header: the context in use against
    /// the window, plus the cached part of the latest prompt. A leading "~" marks
    /// an estimate, shown until the provider reports its own count; an em dash
    /// means there is no figure yet.
    /// </summary>
    private (string Colored, string Plain) UsageText()
    {
        var usage = _agent.LastUsage;
        var windowTokens = _agent.Context.ContextWindowTokens;
        var used = FormatContextUsage(_agent.ContextUsage);
        var window = FormatTokens(windowTokens) + ContextShare(_agent.ContextUsage, windowTokens);
        var cache = usage is null ? "\u2014" : FormatTokens(usage.CachedTokens);
        var plain = $"ctx {used}/{window} \u00b7 cache {cache}";
        var colored =
            $"{TerminalTheme.Muted}ctx {TerminalTheme.Reset}{TerminalTheme.Neutral}{used}{TerminalTheme.Muted}/{window}{TerminalTheme.Reset}" +
            $" {TerminalTheme.Muted}\u00b7 cache {TerminalTheme.Reset}{TerminalTheme.Mint}{cache}{TerminalTheme.Reset}";
        return (colored, plain);
    }

    /// <summary>Time since Noah was opened. It stops when a task list is finished, until there is more work.</summary>
    private string RunningTime() => FormatDuration(_clock.Elapsed);

    /// <summary>"45s", "12m 05s" or "1h 04m".</summary>
    internal static string FormatDuration(TimeSpan time)
        => time.TotalMinutes < 1 ? $"{(int)time.TotalSeconds}s"
            : time.TotalHours < 1 ? $"{time.Minutes}m {time.Seconds:00}s"
            : $"{(int)time.TotalHours}h {time.Minutes:00}m";

    internal static string FormatContextUsage(ContextUsage? usage)
        => usage is null ? "\u2014" : (usage.Estimated ? "~" : string.Empty) + FormatTokens(usage.Tokens);

    internal static string ContextShare(ContextUsage? usage, long windowTokens)
        => usage is null || windowTokens <= 0
            ? string.Empty
            : $" ({Math.Round(100d * usage.Tokens / windowTokens).ToString(CultureInfo.InvariantCulture)}%)";

    private static string FormatTokens(long value)
    {
        if (value >= 1_000_000) return (value / 1_000_000d).ToString("0.#", CultureInfo.InvariantCulture) + "m";
        if (value >= 1_000) return (value / 1_000d).ToString("0.#", CultureInfo.InvariantCulture) + "k";
        return value.ToString(CultureInfo.InvariantCulture);
    }

    private static bool MascotEnabled(int width)
    {
        if (width < 52) return false;
        var setting = Environment.GetEnvironmentVariable("NOAH_MASCOT")
            ?? Environment.GetEnvironmentVariable("IRL_MASCOT");
        if (setting is not null)
        {
            var value = setting.Trim().ToLowerInvariant();
            if (value is "0" or "false" or "off" or "no") return false;
        }
        var noMascot = Environment.GetEnvironmentVariable("NOAH_NO_MASCOT")
            ?? Environment.GetEnvironmentVariable("IRL_NO_MASCOT");
        return string.IsNullOrEmpty(noMascot);
    }

    private static string Fit(string line, int width)
        => TextLayout.Truncate(line, width) + TerminalTheme.Reset;

    private static int SafeWidth()
    {
        try { return Console.WindowWidth > 0 ? Console.WindowWidth : 80; }
        catch { return 80; }
    }

    private int WrapWidth() => Math.Max(1, Math.Min(104, _input.TranscriptWidth));

    // ---- slash commands -------------------------------------------------

    internal async Task RunSlashCommandAsync(string line, CancellationToken ct)
    {
        var parts = line[1..].Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var command = parts.Length > 0 ? parts[0].ToLowerInvariant() : string.Empty;
        var arg = parts.Length > 1 ? parts[1] : null;

        if (command.Length == 0)
        {
            PrintHelp();
            return;
        }

        switch (command)
        {
            case "help":
                PrintHelp();
                break;
            case "quit":
            case "exit":
                throw new TuiExitException();
            case "status":
                if (_vsCodeConnection.State != VsCodeConnectionState.Connected && _vsCodeBridge.IsRunning)
                {
                    var probe = await _vsCodeBridge.ConnectAsync(ct, _agent.WorkingDirectory).ConfigureAwait(false);
                    if (probe.State != _vsCodeConnection.State)
                    {
                        _vsCodeConnection = probe;
                        _input.RefreshBanner();
                    }
                }
                PrintStatus();
                break;
            case "sync":
                var syncPrompt = GenerateSyncPrompt(arg);
                await RunTurnAsync(syncPrompt, ct).ConfigureAwait(false);
                break;
            case "new":
                await StartNewSessionAsync(ct).ConfigureAwait(false);
                break;
            case "tasks":
                await RunTasksCommandAsync(arg, ct).ConfigureAwait(false);
                break;
            case "model":
                if (string.IsNullOrWhiteSpace(arg))
                    PrintModels();
                else
                {
                    _agent.SetModel(arg);
                    _input.RefreshBanner();
                    var profile = _agent.ActiveProfile;
                    _renderer.WriteLine($"{TerminalTheme.Mint}model \u2192{TerminalTheme.Reset} {_agent.Model}" +
                        (profile is null ? string.Empty : $" {TerminalTheme.Muted}(profile: {profile}){TerminalTheme.Reset}"));
                }
                break;
            case "tree":
                PrintTree();
                break;
            case "branch":
                if (Guid.TryParse(arg, out var branchId))
                {
                    _agent.Branch(branchId);
                    Persist();
                    _renderer.WriteLine($"{TerminalTheme.Mint}branched \u2192{TerminalTheme.Reset} {branchId}");
                }
                else
                {
                    _renderer.WriteLine($"{TerminalTheme.Error}usage: /branch <nodeId>{TerminalTheme.Reset}");
                }
                break;
            case "current":
                _renderer.WriteLine($"{TerminalTheme.Muted}current node: {_agent.Tree.CurrentId}{TerminalTheme.Reset}");
                break;
            case "history":
                PrintHistory(100);
                break;
            case "details":
                ShowToolOutput(arg);
                break;
            case "tools":
                foreach (var tool in _agent.Tools.Schemas)
                    _renderer.WriteLine($"{TerminalTheme.Mint}{tool.Name}{TerminalTheme.Reset} {TerminalTheme.Muted}\u2014 {Shorten(tool.Description, 90)}{TerminalTheme.Reset}");
                break;
            case "skills":
                var skills = _agent.Skills.ListSkills();
                foreach (var skill in skills)
                    _renderer.WriteLine($"{TerminalTheme.Amber}{skill.Name}{TerminalTheme.Reset} {TerminalTheme.Muted}\u2014 {skill.Description}{TerminalTheme.Reset}");
                if (!skills.Any())
                    _renderer.WriteLine($"{TerminalTheme.Muted}no skills loaded{TerminalTheme.Reset}");
                break;
            case "businesscentral":
                await ActivateBusinessCentralAsync(ct).ConfigureAwait(false);
                break;
            case "save":
                Persist();
                _renderer.WriteLine($"{TerminalTheme.Mint}session saved{TerminalTheme.Reset} \u2192 {_store?.FilePath}");
                break;
            case "export":
                await ExportAsync(arg, ct);
                break;
            case "config":
                PrintConfig();
                break;
            case "cancel":
                _agent.CancelCurrent();
                _renderer.WriteLine($"{TerminalTheme.Muted}\u21af cancelled{TerminalTheme.Reset}");
                break;
            case "yolo":
                _agent.Guards.Enabled = !_agent.Guards.Enabled;
                SetState(_state);
                _renderer.WriteLine(_agent.Guards.Enabled
                    ? $"{TerminalTheme.Mint}guards ON{TerminalTheme.Reset} {TerminalTheme.Muted}\u2014 sandboxed: path escapes & destructive commands are blocked{TerminalTheme.Reset}"
                    : $"{TerminalTheme.Amber}guards OFF{TerminalTheme.Reset} {TerminalTheme.Muted}\u2014 yolo mode, everything allowed{TerminalTheme.Reset}");
                break;
            default:
                var suggestion = SlashCommands.Closest(command);
                var hint = suggestion is null ? "see /help" : $"did you mean /{suggestion}?";
                _renderer.WriteLine($"{TerminalTheme.Error}unknown command: /{command}{TerminalTheme.Reset} {TerminalTheme.Muted}({hint}){TerminalTheme.Reset}");
                break;
        }
    }

    private void PrintHistory(int maxMessages)
    {
        var messages = _agent.Tree.Linearize();
        var start = Math.Max(0, messages.Count - maxMessages);
        for (var i = start; i < messages.Count; i++)
        {
            var m = messages[i];
            var label = m.Role.ToString().ToLowerInvariant();
            var content = m.Content ?? string.Empty;
            if (m.ToolCalls is { Count: > 0 })
                content = $"{content} \u2192 tool calls: {string.Join(", ", m.ToolCalls.Select(t => t.Name))}";
            _renderer.WriteLine($"{TerminalTheme.Muted}[{label}:{i}]{TerminalTheme.Reset} {Escape(Shorten(content, 220))}");
        }
    }

    private void ShowToolOutput(string? requestedId)
    {
        StoredToolOutput? output;
        if (string.IsNullOrWhiteSpace(requestedId))
        {
            output = _toolOutputs.LastOrDefault();
        }
        else if (int.TryParse(requestedId, out var id))
        {
            output = _toolOutputs.LastOrDefault(item => item.Id == id);
        }
        else
        {
            _renderer.WriteLine($"{TerminalTheme.Error}usage: /details [number]{TerminalTheme.Reset}");
            return;
        }

        if (output is null)
        {
            _renderer.WriteLine($"{TerminalTheme.Muted}no matching tool output is available{TerminalTheme.Reset}");
            return;
        }

        _renderer.WriteLine(string.Empty);
        _renderer.WriteLine(
            $"{TerminalTheme.Teal}{TerminalTheme.Bold}Tool output {output.Id}{TerminalTheme.Reset} " +
            $"{TerminalTheme.Muted}[{Escape(output.Result.ToolName)}]{TerminalTheme.Reset}");
        WriteBody(PrettyToolOutput(output.Result.Text));
    }

    private static string PrettyToolOutput(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions { WriteIndented = true });
        }
        catch (JsonException)
        {
            return text;
        }
    }

    private async Task<bool> StartNewSessionAsync(CancellationToken ct)
    {
        var hasConversation = _agent.Tree.Linearize().Count > 0;
        var archive = ArchiveCurrentSession();
        if (hasConversation && _store is not null && archive is null)
        {
            _renderer.WriteLine(
                $"{TerminalTheme.Error}Could not archive the previous conversation; the existing session was kept.{TerminalTheme.Reset}");
            return false;
        }

        _resumedExistingSession = false;
        _businessCentralPosture = false;
        _businessCentralWorkflowPhase = null;
        _activeWorkflowTask = null;
        _workflowTaskReady = null;
        _toolOutputs.Clear();
        _nextToolOutputId = 0;
        _input.SetTasks(Array.Empty<TaskPaneItem>());
        _input.SetPlaceholder(BottomInputArea.DefaultPlaceholder);
        if (_businessCentralReviewPolicy is not null) _businessCentralReviewPolicy.Enabled = false;
        _agent.Guards.ClearFileAccessConfinement();
        _agent.Context.SystemOverride = _baseSystemOverride;
        BusinessCentralToolVisibility.Update(_agent, active: false);

        var sessionId = await _agent.StartNewSessionAsync(ct).ConfigureAwait(false);
        _assistantStarted = false;
        _streamedThisCall = false;
        SetState(RunState.Ready);
        Persist();

        if (_interactive)
        {
            _input.ClearTranscript();
            _input.TryStart(BuildBannerLines);
        }
        UpdateHint();
        _renderer.WriteLine($"{TerminalTheme.Mint}new session{TerminalTheme.Reset} {TerminalTheme.Muted}\u2192 {sessionId}{TerminalTheme.Reset}");
        if (archive is not null)
            _renderer.WriteLine($"{TerminalTheme.Muted}previous conversation archived \u2192 {Escape(archive)}{TerminalTheme.Reset}");
        if (_taskRun is { } run)
        {
            // The list outlives the conversation; the task that lost its context does not.
            try
            {
                run.ClearActive();
                ShowTaskPane(run);
            }
            catch (Exception ex) when (IsFileProblem(ex)) { ReportTaskFileProblem(ex); }
        }
        return true;
    }

    /// <summary>
    /// Makes restoration of persisted TUI context explicit. Non-interactive modes retain their
    /// deterministic loading behavior and do not call this method automatically.
    /// </summary>
    internal async Task<bool> ResolveStartupSessionAsync(CancellationToken ct)
    {
        var messages = _agent.Tree.Linearize();
        if (messages.Count == 0) return false;

        var lastUserRequest = messages
            .LastOrDefault(message => message.Role == MessageRole.User)?.Content;
        var resume = $"Resume previous session ({messages.Count} messages)";
        if (!string.IsNullOrWhiteSpace(lastUserRequest))
        {
            var summary = Shorten(lastUserRequest.Replace('\r', ' ').Replace('\n', ' ').Trim(), 72);
            resume += $" \u2014 {summary}";
        }

        var selection = await SelectFromComposerAsync(
            "A previous conversation exists for this workspace. How would you like to continue?",
            [resume, "Start a new session (archive the previous conversation)"],
            ct).ConfigureAwait(false);
        if (selection == 0)
        {
            _resumedExistingSession = true;
            _renderer.WriteLine(
                $"{TerminalTheme.Mint}resumed previous session{TerminalTheme.Reset} " +
                $"{TerminalTheme.Muted}\u00b7 {messages.Count} messages in context{TerminalTheme.Reset}");
            return true;
        }

        if (await StartNewSessionAsync(ct).ConfigureAwait(false)) return false;

        _resumedExistingSession = true;
        return true;
    }

    private string? ArchiveCurrentSession()
    {
        if (_store is null || _agent.Tree.Linearize().Count == 0) return null;

        var activePath = Path.GetFullPath(_store.FilePath, _agent.WorkingDirectory);
        var directory = Path.Combine(Path.GetDirectoryName(activePath) ?? _agent.WorkingDirectory, "sessions");
        var archive = Path.Combine(
            directory,
            $"session-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{_agent.SessionId}.json");
        try
        {
            new SessionFileStore(archive).Save(_agent.Tree);
            return archive;
        }
        catch
        {
            return null;
        }
    }

    private void PrintTree()
    {
        var root = new Tree("[#67e8f9]session tree[/]");
        var nodes = _agent.Tree.AllNodes();
        var byParent = nodes
            .GroupBy(n => n.ParentId ?? Guid.Empty)
            .ToDictionary(g => g.Key, g => g.ToList());
        AddChildren(root, null, byParent, _agent.Tree.CurrentId);
        WriteRenderable(root);
        _renderer.WriteLine($"{TerminalTheme.Muted}current: {_agent.Tree.CurrentId}{TerminalTheme.Reset}");
    }

    private void AddChildren(IHasTreeNodes branch, Guid? parentId,
        Dictionary<Guid, List<Noah.Sdk.Session.TreeNodeInfo>> byParent,
        Guid currentId)
    {
        if (!byParent.TryGetValue(parentId ?? Guid.Empty, out var children)) return;
        foreach (var node in children)
        {
            var sub = branch.AddNode(TreeText.Label(node.Id, node.MessageCount, node.BranchLabel, node.Id == currentId));
            AddChildren(sub, node.Id, byParent, currentId);
        }
    }

    private async Task ExportAsync(string? arg, CancellationToken ct)
    {
        var defaultDir = Directory.Exists(Path.Combine(_agent.WorkingDirectory, ".noah"))
            ? Path.Combine(_agent.WorkingDirectory, ".noah")
            : Directory.Exists(Path.Combine(_agent.WorkingDirectory, ".irl"))
                ? Path.Combine(_agent.WorkingDirectory, ".irl")
                : Path.Combine(_agent.WorkingDirectory, ".noah");
        var path = arg ?? Path.Combine(defaultDir, $"session-{DateTime.UtcNow:yyyyMMddHHmmss}.json");
        var fullPath = Path.GetFullPath(path, _agent.WorkingDirectory);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var isHtml = fullPath.EndsWith(".html", StringComparison.OrdinalIgnoreCase);
        var content = isHtml ? SessionExporter.ToHtml(_agent.Tree) : SessionExporter.ToJson(_agent.Tree);
        await File.WriteAllTextAsync(fullPath, content, ct);
        _renderer.WriteLine($"{TerminalTheme.Mint}exported{TerminalTheme.Reset} \u2192 {fullPath} [{(isHtml ? "html" : "json")}]");
    }

    private void PrintModels()
    {
        var profile = _agent.ActiveProfile;
        _renderer.WriteLine($"{TerminalTheme.Muted}active: {TerminalTheme.Neutral}{_agent.Model}{TerminalTheme.Reset}" +
            (profile is null ? string.Empty : $" {TerminalTheme.Muted}(profile: {profile}){TerminalTheme.Reset}"));

        var profiles = _agent.ModelProfiles;
        if (profiles.Count == 0)
        {
            _renderer.WriteLine($"{TerminalTheme.Muted}no named model profiles configured \u2014 add a 'models' map to .noah/config.json{TerminalTheme.Reset}");
            return;
        }

        _renderer.WriteLine($"{TerminalTheme.Muted}profiles (switch with /model <name>):{TerminalTheme.Reset}");
        foreach (var info in profiles)
        {
            var marker = info.Active ? $"{TerminalTheme.Mint}\u25cf{TerminalTheme.Reset}" : " ";
            _renderer.WriteLine($" {marker} {TerminalTheme.Teal}{info.Name}{TerminalTheme.Reset} {TerminalTheme.Muted}\u2192 {info.Model}{TerminalTheme.Reset}");
        }
        var consultant = _agent.ConsultModel;
        if (consultant is not null)
            _renderer.WriteLine($"{TerminalTheme.Muted}consult_model default: {consultant}{TerminalTheme.Reset}");
    }

    private void PrintConfig()
    {
        var o = _agent.Options;
        _renderer.WriteLine($"{TerminalTheme.Muted}provider: {o.Kind} \u2022 model: {o.Model} \u2022 base-url: {o.BaseUrl ?? "(default)"} \u2022 key: {(o.ApiKey is null ? "none" : "set")} \u2022 max-tokens: {o.MaxTokens} \u2022 auto-output: {o.MaxAutoOutputTokens} ({o.MaxOutputRetries} retries){TerminalTheme.Reset}");
        _renderer.WriteLine($"{TerminalTheme.Muted}guards: {(_agent.Guards.Enabled ? "ON (sandbox)" : "off (yolo)")} \u2014 toggle with /yolo{TerminalTheme.Reset}");
        var consultant = _agent.ConsultModel;
        _renderer.WriteLine($"{TerminalTheme.Muted}consult_model: {(consultant is null ? "none (no model profiles configured)" : consultant)}{TerminalTheme.Reset}");
    }

    private void PrintStatus()
    {
        _renderer.WriteLine($"{TerminalTheme.Bold}{TerminalTheme.Mint}Noah{TerminalTheme.Reset} {TerminalTheme.Muted}v{Program.Version}{TerminalTheme.Reset}");
        _renderer.WriteLine($"{TerminalTheme.Teal}model{TerminalTheme.Reset}     {TerminalTheme.Neutral}{_agent.Model}{TerminalTheme.Reset}" +
            (_agent.ActiveProfile is { } active ? $" {TerminalTheme.Muted}(profile: {active}){TerminalTheme.Reset}" : string.Empty));
        _renderer.WriteLine($"{TerminalTheme.Teal}consult{TerminalTheme.Reset}   {TerminalTheme.Neutral}{_agent.ConsultModel ?? "none"}{TerminalTheme.Reset}");
        _renderer.WriteLine($"{TerminalTheme.Teal}directory{TerminalTheme.Reset} {TerminalTheme.Neutral}{_agent.WorkingDirectory}{TerminalTheme.Reset}");
        _renderer.WriteLine($"{TerminalTheme.Teal}session{TerminalTheme.Reset}   {TerminalTheme.Neutral}{_agent.SessionId}{TerminalTheme.Reset}");
        _renderer.WriteLine($"{TerminalTheme.Teal}approvals{TerminalTheme.Reset} {TerminalTheme.Mint}{(_agent.Guards.Enabled ? "on (sandbox)" : "off")}{TerminalTheme.Reset}");
        _renderer.WriteLine($"{TerminalTheme.Teal}provider{TerminalTheme.Reset}  {TerminalTheme.Neutral}{_agent.Options.Kind}{(_agent.Options.BaseUrl is null ? string.Empty : " \u2022 " + _agent.Options.BaseUrl)}{TerminalTheme.Reset}");
        _renderer.WriteLine($"{TerminalTheme.Teal}posture{TerminalTheme.Reset}   {TerminalTheme.Neutral}{(_businessCentralPosture ? "Business Central" : "general")}{TerminalTheme.Reset}");
        _renderer.WriteLine($"{TerminalTheme.Teal}VS Code{TerminalTheme.Reset}   {VsCodeConnectionText()}");
    }

    private string VsCodeConnectionText()
        => $"{VsCodeConnectionColor()}{Escape(_vsCodeConnection.Message)}{TerminalTheme.Reset}";

    private string VsCodeConnectionColor()
        => _vsCodeConnection.State switch
        {
            VsCodeConnectionState.Connected => TerminalTheme.Mint,
            VsCodeConnectionState.Connecting => TerminalTheme.Teal,
            _ => TerminalTheme.Amber,
        };

    internal async Task CheckVsCodeAsync(CancellationToken ct)
        => _vsCodeConnection = await _vsCodeBridge.ConnectAsync(ct, _agent.WorkingDirectory).ConfigureAwait(false);

    internal async Task EnsureVsCodeRunningAsync(CancellationToken ct)
    {
        var refreshed = await _vsCodeBridge.ConnectAsync(ct, _agent.WorkingDirectory).ConfigureAwait(false);
        _vsCodeConnection = refreshed;
        _input.RefreshBanner();

        if (refreshed.State == VsCodeConnectionState.Connected)
            return;

        if (refreshed.State == VsCodeConnectionState.NotRunning)
        {
            _vsCodeOffered = true;
            if (await ConfirmFromComposerAsync(
                "VS Code is not running. Would you like to launch it with this workspace trusted for the editor session?", ct)
                .ConfigureAwait(false))
                await OpenVsCodeAsync(trustWorkspace: true, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Asks once, at startup, whether to open the project in VS Code, unless it is open there
    /// already. VS Code then asks its own question about trusting a folder it has not seen.
    /// </summary>
    internal async Task OfferVsCodeAsync(CancellationToken ct)
    {
        if (_vsCodeOffered || !_vsCodeBridge.CanOpen) return;
        _vsCodeOffered = true;

        var closed = _vsCodeConnection.State switch
        {
            VsCodeConnectionState.NotRunning => true,
            VsCodeConnectionState.Connected => _vsCodeConnection.ProjectOpen == false,
            // Running without a window, as on a Mac after the last one is closed.
            VsCodeConnectionState.ExtensionUnavailable => _vsCodeBridge.HasExtension,
            _ => false,
        };
        if (!closed) return;

        if (await ConfirmFromComposerAsync(
                "Open this project in VS Code? You can then watch files as they are written.", ct)
            .ConfigureAwait(false))
            await OpenVsCodeAsync(trustWorkspace: false, ct).ConfigureAwait(false);
    }

    private async Task OpenVsCodeAsync(bool trustWorkspace, CancellationToken ct)
    {
        _openingVsCode = true;
        try
        {
            _vsCodeConnection = new(
                VsCodeConnectionState.Connecting,
                "Launching VS Code and awaiting review extension\u2026");
            _input.RefreshBanner();
            _renderer.WriteLine($"{TerminalTheme.Muted}Launching VS Code\u2026{TerminalTheme.Reset}");
            _vsCodeConnection = await _vsCodeBridge
                .LaunchAndConnectAsync(_agent.WorkingDirectory, ct, trustWorkspace).ConfigureAwait(false);
            _input.RefreshBanner();
            if (_vsCodeConnection.State == VsCodeConnectionState.Connected)
                _renderer.WriteLine($"{TerminalTheme.Mint}\u2713 {Escape(_vsCodeConnection.Message)}{TerminalTheme.Reset}");
            else
                _renderer.WriteLine($"{TerminalTheme.Amber}\u25cb {Escape(_vsCodeConnection.Message)}{TerminalTheme.Reset}");
        }
        finally
        {
            _openingVsCode = false;
        }
    }

    internal async Task OfferBusinessCentralSkillAsync(CancellationToken ct)
    {
        const string skillName = "business-central-al";
        if (_businessCentralSkillOffered || _businessCentralPosture)
            return;

        _businessCentralSkillOffered = true;
        if (!File.Exists(Path.Combine(_agent.WorkingDirectory, "app.json")))
            return;
        if (!_agent.Skills.ListSkills().Any(skill =>
                skill.Name.Equals(skillName, StringComparison.OrdinalIgnoreCase)))
            return;

        if (await ConfirmFromComposerAsync(
                $"Business Central extension detected. Load the '{skillName}' skill?", ct)
            .ConfigureAwait(false))
        {
            await ActivateBusinessCentralAsync(ct).ConfigureAwait(false);
            if (_businessCentralPosture && !_resumedExistingSession)
                await OfferExistingExtensionStarterAsync(ct).ConfigureAwait(false);
        }
    }

    internal static IReadOnlyList<string> ExistingExtensionStarterPrompts { get; } =
    [
        "What does this extension do?",
        "Review this extension",
        "Help me plan a change",
        "I'll describe what I need",
    ];

    private async Task OfferExistingExtensionStarterAsync(CancellationToken ct)
    {
        var selection = await SelectFromComposerAsync(
            "How would you like to start with this existing extension?",
            ExistingExtensionStarterPrompts,
            ct).ConfigureAwait(false);
        if (selection == ExistingExtensionStarterPrompts.Count - 1) return;

        await RunTurnAsync(ExistingExtensionStarterPrompts[selection], ct).ConfigureAwait(false);
    }

    /// <summary>Applies the Business Central instructions, file boundary and review rules.</summary>
    private void EnterBusinessCentralPosture(string instructions)
    {
        var repositoryBoundary = BusinessCentralRepositoryScope.FindBoundary(_agent.WorkingDirectory);
        _agent.Guards.ConfineFileAccessTo(repositoryBoundary);
        _businessCentralReviewPolicy ??= new BusinessCentralReviewPolicy(_agent.WorkingDirectory);
        _businessCentralReviewPolicy.Enabled = true;
        if (!_businessCentralReviewHookRegistered)
        {
            _agent.Hooks.OnToolCall(_businessCentralReviewPolicy.EvaluateAsync);
            _businessCentralReviewHookRegistered = true;
        }
        var existing = _agent.Context.SystemOverride;
        _agent.Context.SystemOverride = string.Join("\n\n",
            new[]
            {
                existing,
                BusinessCentralPrompt.Default,
                (_agent.Services.GetService(typeof(BusinessCentralAuthoringOptions))
                    as BusinessCentralAuthoringOptions ?? new BusinessCentralAuthoringOptions()).PromptSection(),
                $"### Business Central repository boundary\nLocal source access is confined to: {repositoryBoundary}",
                $"### Loaded skill: {BusinessCentralSkill}\n{instructions}",
            }
                .Where(x => !string.IsNullOrWhiteSpace(x)));
        _businessCentralPosture = true;
        BusinessCentralToolVisibility.Update(_agent, active: true);
    }

    internal async Task ActivateBusinessCentralAsync(CancellationToken ct)
    {
        const string skillName = "business-central-al";
        var instructions = await _agent.Skills.GetInstructionsAsync(skillName, ct).ConfigureAwait(false);
        if (instructions is null)
        {
            _renderer.WriteLine($"{TerminalTheme.Error}Business Central skill '{skillName}' was not found.{TerminalTheme.Reset}");
            return;
        }

        if (!_businessCentralPosture) EnterBusinessCentralPosture(instructions);

        var existingProject = File.Exists(Path.Combine(_agent.WorkingDirectory, "app.json"));
        _input.SetPlaceholder(existingProject
            ? "What would you like to change or investigate?"
            : "What do you want this Business Central extension to do?");
        _input.RefreshBanner();
        if (_interactive && _vsCodeConnection.State != VsCodeConnectionState.Connected)
        {
            await EnsureVsCodeRunningAsync(ct).ConfigureAwait(false);
        }
        var activeLogger = _agent.Services.GetService(typeof(ActivityLogger)) as ActivityLogger;
        var emptyDirectory = !AlInitTool.HasExistingUserContent(_agent.WorkingDirectory, activeLogger?.FilePath);
        await WriteBusinessCentralOverviewAsync(
            animateProcess: emptyDirectory && _interactive, ct).ConfigureAwait(false);
        if (!emptyDirectory)
        {
            var detail = existingProject
                ? "existing AL project detected; describe a change or a problem to investigate."
                : "the working directory is not empty and no root app.json was found; no extension was provisioned.";
            _renderer.WriteLine($"{TerminalTheme.Mint}Business Central posture active{TerminalTheme.Reset} " +
                $"{TerminalTheme.Amber}\u2014 {detail}{TerminalTheme.Reset}");
            return;
        }

        _renderer.WriteLine($"{TerminalTheme.Mint}\u2713 working directory is empty:{TerminalTheme.Reset} {_agent.WorkingDirectory}");
        if (!await ConfirmFromComposerAsync(
                "Provision an empty Business Central extension and initialize local Git tracking here?", ct)
            .ConfigureAwait(false))
        {
            _renderer.WriteLine($"{TerminalTheme.Muted}Business Central posture active \u2014 provisioning cancelled.{TerminalTheme.Reset}");
            return;
        }

        var profile = await SelectBusinessCentralProfileAsync(ct).ConfigureAwait(false);
        var applicationVersion = await ReadApplicationVersionAsync(profile, ct).ConfigureAwait(false);
        if (applicationVersion is null)
        {
            _renderer.WriteLine($"{TerminalTheme.Error}A target BC application version is required to create the project and download symbols; no files were created.{TerminalTheme.Reset}");
            return;
        }
        var range = await ReadObjectIdRangeAsync(profile?.IdFrom, profile?.IdTo, ct).ConfigureAwait(false);
        if (range is null)
        {
            _renderer.WriteLine($"{TerminalTheme.Error}Invalid object ID range; no files were created.{TerminalTheme.Reset}");
            return;
        }

        if (!_agent.Tools.TryGet("al_init", out var init))
        {
            _renderer.WriteLine($"{TerminalTheme.Error}The Business Central extension is not registered (missing al_init).{TerminalTheme.Reset}");
            return;
        }

        var initArguments = new Dictionary<string, object?>
        {
            ["idFrom"] = range.Value.From,
            ["idTo"] = range.Value.To,
        };
        AddProfileArguments(initArguments, profile);
        if (applicationVersion is not null)
        {
            initArguments["application"] = applicationVersion;
            initArguments["platform"] = profile?.Platform ?? applicationVersion;
            if (string.IsNullOrWhiteSpace(profile?.Runtime) && RuntimeForApplication(applicationVersion) is { } runtime)
                initArguments["runtime"] = runtime;
        }
        var result = await init.ExecuteAsync(new ToolContext
        {
            Services = _agent.Services,
            UserInterface = _agent.Services.Get<Noah.Sdk.UI.IUserInterface>(),
            WorkingDirectory = _agent.WorkingDirectory,
        }, NoahJson.Parse(NoahJson.Serialize(initArguments)), ct).ConfigureAwait(false);

        if (result.IsError)
        {
            _renderer.WriteLine($"{TerminalTheme.Error}{Escape(result.ToText())}{TerminalTheme.Reset}");
            return;
        }

        using var output = JsonDocument.Parse(result.ToText());
        var objectRange = output.RootElement.GetProperty("objectIdRange");
        _renderer.WriteLine($"{TerminalTheme.Mint}Business Central posture active{TerminalTheme.Reset} " +
            $"{TerminalTheme.Muted}\u2014 empty extension provisioned with object IDs " +
            $"{objectRange.GetProperty("from").GetInt32()}-{objectRange.GetProperty("to").GetInt32()}{TerminalTheme.Reset}");

        if (output.RootElement.TryGetProperty("git", out var git))
        {
            var warning = git.TryGetProperty("warning", out var warningElement)
                ? warningElement.GetString()
                : null;
            if (!string.IsNullOrWhiteSpace(warning))
            {
                _renderer.WriteLine($"{TerminalTheme.Amber}{Escape(warning)}{TerminalTheme.Reset}");
            }
            else if (git.TryGetProperty("baselineCommitCreated", out var committed) && committed.GetBoolean())
            {
                var revision = git.TryGetProperty("commit", out var commitElement)
                    ? commitElement.GetString()
                    : null;
                var suffix = string.IsNullOrWhiteSpace(revision)
                    ? string.Empty
                    : $" ({Escape(revision[..Math.Min(8, revision.Length)])})";
                _renderer.WriteLine($"{TerminalTheme.Mint}\u2713 Git repository initialized on main with baseline commit{suffix}{TerminalTheme.Reset}");
            }
        }

        if (applicationVersion is not null)
            await DownloadInitialSymbolsAsync(ct).ConfigureAwait(false);
    }

    private async Task DownloadInitialSymbolsAsync(CancellationToken ct)
    {
        if (!_agent.Tools.TryGet("al_downloadsymbols", out var downloader))
        {
            _renderer.WriteLine($"{TerminalTheme.Amber}Symbol download unavailable: al_downloadsymbols is not registered.{TerminalTheme.Reset}");
            return;
        }

        _renderer.WriteLine($"{TerminalTheme.Teal}Downloading Business Central symbols from global sources\u2026{TerminalTheme.Reset}");
        SetState(RunState.Running, "Downloading Business Central symbols");
        ToolResult result;
        try
        {
            result = await downloader.ExecuteAsync(new ToolContext
            {
                Services = _agent.Services,
                UserInterface = _agent.Services.Get<Noah.Sdk.UI.IUserInterface>(),
                WorkingDirectory = _agent.WorkingDirectory,
            }, NoahJson.Parse("""{"globalSourcesOnly":true}"""), ct).ConfigureAwait(false);
        }
        finally
        {
            SetState(RunState.Ready);
        }

        if (result.IsError)
        {
            _renderer.WriteLine($"{TerminalTheme.Amber}Automatic symbol download did not complete.{TerminalTheme.Reset} " +
                $"{TerminalTheme.Muted}{Escape(result.ToText())} The project was kept; retry with al_downloadsymbols " +
                $"or use AL: Download Symbols in VS Code.{TerminalTheme.Reset}");
            return;
        }

        using var output = JsonDocument.Parse(result.ToText());
        var packages = output.RootElement.TryGetProperty("symbolPackages", out var packageList)
            ? packageList.GetArrayLength()
            : 0;
        _renderer.WriteLine($"{TerminalTheme.Mint}\u2713 Business Central symbols ready{TerminalTheme.Reset} " +
            $"{TerminalTheme.Muted}\u2014 {packages} package{(packages == 1 ? string.Empty : "s")} in .alpackages{TerminalTheme.Reset}");

        if (!await ConfirmFromComposerAsync(
                "Build the extension now with the AL build tools to verify the development environment?", ct)
            .ConfigureAwait(false))
        {
            _renderer.WriteLine($"{TerminalTheme.Muted}Initial build skipped \u2014 symbols are ready, but the development environment has not been compile-verified.{TerminalTheme.Reset}");
            return;
        }

        await BuildInitialExtensionAsync(ct).ConfigureAwait(false);
    }

    private async Task BuildInitialExtensionAsync(CancellationToken ct)
    {
        if (!_agent.Tools.TryGet("al_build", out var builder))
        {
            _renderer.WriteLine($"{TerminalTheme.Amber}Build verification unavailable: al_build is not registered.{TerminalTheme.Reset}");
            return;
        }

        _renderer.WriteLine($"{TerminalTheme.Teal}Building the initial Business Central extension\u2026{TerminalTheme.Reset}");
        SetState(RunState.Running, "Compiling the Business Central extension");
        ToolResult result;
        try
        {
            result = await builder.ExecuteAsync(new ToolContext
            {
                Services = _agent.Services,
                UserInterface = _agent.Services.Get<Noah.Sdk.UI.IUserInterface>(),
                WorkingDirectory = _agent.WorkingDirectory,
            }, NoahJson.Parse("{}"), ct).ConfigureAwait(false);
        }
        finally
        {
            SetState(RunState.Ready);
        }

        if (result.IsError)
        {
            _renderer.WriteLine($"{TerminalTheme.Amber}The AL build did not complete; the development environment is not yet verified.{TerminalTheme.Reset} " +
                $"{TerminalTheme.Muted}{Escape(result.ToText())}{TerminalTheme.Reset}");
            return;
        }

        using var output = JsonDocument.Parse(result.ToText());
        var artifact = output.RootElement.TryGetProperty("output", out var outputPath)
            ? $" \u2014 {Escape(outputPath.GetString() ?? string.Empty)}"
            : string.Empty;
        _renderer.WriteLine($"{TerminalTheme.Mint}\u2713 AL development environment ready{TerminalTheme.Reset} " +
            $"{TerminalTheme.Muted}\u2014 the initial extension compiled successfully{artifact}{TerminalTheme.Reset}");
    }

    private async Task WriteBusinessCentralOverviewAsync(bool animateProcess, CancellationToken ct)
    {
        if (animateProcess) SetState(RunState.Running, "Loading the Business Central workflow");
        try
        {
            var overview = BusinessCentralOverviewLines();
            _renderer.WriteLine($"{TerminalTheme.Bold}{TerminalTheme.Mint}{overview[0]}{TerminalTheme.Reset}");
            foreach (var line in overview.Skip(1))
            {
                if (animateProcess) await Task.Delay(110, ct).ConfigureAwait(false);
                _renderer.WriteLine($"{TerminalTheme.Muted}{line}{TerminalTheme.Reset}");
            }

            if (!animateProcess) return;
            await Task.Delay(160, ct).ConfigureAwait(false);
            foreach (var line in BusinessCentralProcessDiagramLines())
            {
                _renderer.WriteLine($"{TerminalTheme.Teal}{line}{TerminalTheme.Reset}");
                await Task.Delay(85, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (animateProcess) SetState(RunState.Ready);
        }
    }

    internal static IReadOnlyList<string> BusinessCentralOverviewLines() =>
    [
        "Business Central extension workflows",
        "Defined changes follow specification review → implementation plan review → reviewed implementation → verification; reported problems are investigated before any fix workflow begins.",
        "The agent can inspect app.json, AL source, symbols and object IDs; scaffold projects; research Microsoft Learn; propose reviewed edits; compile; and produce verification evidence.",
        "You approve the specification, plan and source changes. Publishing, installation and schema/data upgrades only run when explicitly requested.",
        "Context starts at 256k for a new workflow and can increase during planning when the selected model supports it.",
    ];

    internal static IReadOnlyList<string> BusinessCentralProcessDiagramLines()
    {
        const string indent = "    ";
        const int labelWidth = 24;
        var stages = new[]
        {
            "1  Discover & clarify",
            "2  Specify & approve",
            "3  Plan & approve",
            "4  Implement in order",
            "5  Build & verify",
        };
        var horizontal = new string('─', labelWidth + 2);
        var rows = new List<string> { string.Empty };
        for (var index = 0; index < stages.Length; index++)
        {
            rows.Add($"{indent}┌{horizontal}┐");
            rows.Add($"{indent}│ {stages[index].PadRight(labelWidth)} │");
            rows.Add($"{indent}└{horizontal}┘");
            if (index < stages.Length - 1)
                rows.Add(indent + new string(' ', (labelWidth + 2) / 2) + "↓");
        }
        rows.Add(string.Empty);
        return rows;
    }

    internal Func<string, Task<bool>>? ConfirmHandler { get; set; }
    internal Func<string, IReadOnlyList<string>, Task<int>>? SelectHandler { get; set; }

    private async Task<bool> ConfirmFromComposerAsync(string question, CancellationToken ct)
    {
        if (ConfirmHandler is not null)
            return await ConfirmHandler(question).ConfigureAwait(false);

        var previousState = BeginComposerQuestion("Answer yes or no…");
        try
        {
        while (true)
        {
            _renderer.WriteLine($"{TerminalTheme.Teal}{question}{TerminalTheme.Reset} {TerminalTheme.Muted}[Y/n]{TerminalTheme.Reset}");
            var response = await ReadPromptLineAsync(ct).ConfigureAwait(false);
            if (response is null) return false;
            var answer = response.Trim();
            if (answer.Length == 0 || answer.Equals("y", StringComparison.OrdinalIgnoreCase) || answer.Equals("yes", StringComparison.OrdinalIgnoreCase))
                return true;
            if (answer.Equals("n", StringComparison.OrdinalIgnoreCase) || answer.Equals("no", StringComparison.OrdinalIgnoreCase))
                return false;
            _renderer.WriteLine($"{TerminalTheme.Amber}Please answer yes or no.{TerminalTheme.Reset}");
        }
        }
        finally
        {
            EndComposerQuestion(previousState);
        }
    }

    private async Task<string> InputFromComposerAsync(string question, string? defaultValue, CancellationToken ct)
    {
        var previousState = BeginComposerQuestion("Type your answer…");
        try
        {
            var suffix = string.IsNullOrWhiteSpace(defaultValue)
                ? string.Empty
                : $" {TerminalTheme.Muted}[{Escape(defaultValue)}]{TerminalTheme.Reset}";
            _renderer.WriteLine($"{TerminalTheme.Teal}{Escape(question)}{TerminalTheme.Reset}{suffix}");
            var response = await ReadPromptLineAsync(ct).ConfigureAwait(false);
            return string.IsNullOrEmpty(response) ? defaultValue ?? string.Empty : response;
        }
        finally
        {
            EndComposerQuestion(previousState);
        }
    }

    private async Task<int> SelectFromComposerAsync(
        string question,
        IReadOnlyList<string> options,
        CancellationToken ct)
    {
        if (options.Count == 0) throw new ArgumentException("At least one option is required.", nameof(options));
        if (SelectHandler is not null)
        {
            var selected = await SelectHandler(question, options).ConfigureAwait(false);
            if (selected < 0 || selected >= options.Count)
                throw new InvalidOperationException("The interactive selection returned an invalid option.");
            return selected;
        }

        var previousState = BeginComposerQuestion($"Choose 1–{options.Count}…");
        try
        {
            _renderer.WriteLine($"{TerminalTheme.Teal}{Escape(question)}{TerminalTheme.Reset}");
            for (var index = 0; index < options.Count; index++)
                _renderer.WriteLine($"{TerminalTheme.Mint}{index + 1}.{TerminalTheme.Reset} {Escape(options[index])}");

            while (true)
            {
                _renderer.WriteLine($"{TerminalTheme.Teal}Choose an option{TerminalTheme.Reset} {TerminalTheme.Muted}[1]{TerminalTheme.Reset}");
                var response = await ReadPromptLineAsync(ct).ConfigureAwait(false);
                if (response is null || string.IsNullOrWhiteSpace(response)) return 0;
                if (int.TryParse(response.Trim(), out var selection)
                    && selection >= 1
                    && selection <= options.Count)
                    return selection - 1;
                _renderer.WriteLine($"{TerminalTheme.Amber}Choose a number from 1 to {options.Count}.{TerminalTheme.Reset}");
            }
        }
        finally
        {
            EndComposerQuestion(previousState);
        }
    }

    private Task NotifyInComposerAsync(string message, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _renderer.WriteLinePreservingCodeActivity(
            $"{TerminalTheme.Muted}• {Escape(message)}{TerminalTheme.Reset}");
        return Task.CompletedTask;
    }

    private (RunState State, string? Tool, string Placeholder) BeginComposerQuestion(string placeholder)
    {
        var previous = (_state, _runningTool, _input.PlaceholderText);
        SetState(RunState.Waiting);
        _input.SetPlaceholder(placeholder);
        return previous;
    }

    private void EndComposerQuestion((RunState State, string? Tool, string Placeholder) previous)
    {
        _input.SetPlaceholder(previous.Placeholder);
        SetState(previous.State, previous.Tool);
    }

    private async Task<BusinessCentralEnvironmentProfile?> SelectBusinessCentralProfileAsync(CancellationToken ct)
    {
        if (_businessCentralProfiles.Count == 0) return null;

        _renderer.WriteLine($"{TerminalTheme.Teal}Customer environment:{TerminalTheme.Reset}");
        _renderer.WriteLine($"{TerminalTheme.Muted}0. None (dependency-free empty extension){TerminalTheme.Reset}");
        for (var i = 0; i < _businessCentralProfiles.Count; i++)
            _renderer.WriteLine($"{TerminalTheme.Mint}{i + 1}.{TerminalTheme.Reset} {_businessCentralProfiles[i].Name}");
        while (true)
        {
            _renderer.WriteLine($"{TerminalTheme.Teal}Select environment{TerminalTheme.Reset} {TerminalTheme.Muted}[0]{TerminalTheme.Reset}");
            var response = await ReadPromptLineAsync(ct).ConfigureAwait(false);
            if (response is null || string.IsNullOrWhiteSpace(response) || response.Trim() == "0") return null;
            if (int.TryParse(response.Trim(), out var selection)
                && selection > 0
                && selection <= _businessCentralProfiles.Count)
                return _businessCentralProfiles[selection - 1];
            _renderer.WriteLine($"{TerminalTheme.Amber}Choose a number from 0 to {_businessCentralProfiles.Count}.{TerminalTheme.Reset}");
        }
    }

    private async Task<(int From, int To)?> ReadObjectIdRangeAsync(int? profileFrom, int? profileTo, CancellationToken ct)
    {
        var defaultFrom = profileFrom ?? 50_100;
        var defaultTo = profileTo ?? (defaultFrom + 49);
        _renderer.WriteLine($"{TerminalTheme.Teal}Object ID range?{TerminalTheme.Reset} {TerminalTheme.Muted}[{defaultFrom}-{defaultTo}]{TerminalTheme.Reset}");
        var response = await ReadPromptLineAsync(ct).ConfigureAwait(false);
        if (response is null) return null;
        var input = response.Trim();
        if (input.Length == 0) return (defaultFrom, defaultTo);

        input = input.Replace("..", "-", StringComparison.Ordinal);
        var parts = input.Split('-', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2
            || !int.TryParse(parts[0], out var from)
            || !int.TryParse(parts[1], out var to)
            || from < 1
            || to < from)
            return null;
        return (from, to);
    }

    private async Task<string?> ReadApplicationVersionAsync(
        BusinessCentralEnvironmentProfile? profile,
        CancellationToken ct)
    {
        if (NormalizeVersion(profile?.Application) is { } configured) return configured;

        while (true)
        {
            _renderer.WriteLine($"{TerminalTheme.Teal}Target BC application version?{TerminalTheme.Reset} " +
                $"{TerminalTheme.Muted}(use the major version shown in Help & Support; required to download symbols){TerminalTheme.Reset}");
            var response = await ReadPromptLineAsync(ct).ConfigureAwait(false);
            if (response is null) return null;
            var version = NormalizeVersion(response);
            if (version is not null) return version;
            _renderer.WriteLine($"{TerminalTheme.Amber}Enter one to four numeric version parts, such as 28 or 28.0.0.0.{TerminalTheme.Reset}");
        }
    }

    internal static string? NormalizeVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var parts = value.Trim().Split('.');
        if (parts.Length is < 1 or > 4 || parts.Any(x => !int.TryParse(x, out var number) || number < 0)) return null;
        return string.Join('.', parts.Concat(Enumerable.Repeat("0", 4 - parts.Length)));
    }

    internal static string? RuntimeForApplication(string applicationVersion)
    {
        if (!Version.TryParse(applicationVersion, out var version) || version.Major < 12) return null;
        return $"{version.Major - 11}.0";
    }

    private static void AddProfileArguments(
        Dictionary<string, object?> arguments,
        BusinessCentralEnvironmentProfile? profile)
    {
        if (profile is null) return;
        Add("publisher", profile.Publisher);
        Add("application", profile.Application);
        Add("platform", profile.Platform);
        Add("runtime", profile.Runtime);
        Add("environmentType", profile.EnvironmentType);
        Add("environmentName", profile.EnvironmentName);
        Add("tenant", profile.Tenant);
        Add("company", profile.Company);
        Add("server", profile.Server);
        Add("serverInstance", profile.ServerInstance);
        Add("authentication", profile.Authentication);

        void Add(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) arguments[name] = value;
        }
    }

    private async Task<string?> ReadPromptLineAsync(CancellationToken ct)
        => _interactive
            ? await ReadSubmittedLineAsync(ct).ConfigureAwait(false)
            : ReadPlainLine();

    private void PrintHelp() => WriteRenderable(HelpText.Table());

    private void WriteRenderable(IRenderable renderable)
    {
        var writer = new StringWriter();
        var capture = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = Console.IsOutputRedirected ? AnsiSupport.No : AnsiSupport.Yes,
            ColorSystem = ColorSystemSupport.TrueColor,
            Out = new AnsiConsoleOutput(writer),
        });
        capture.Profile.Width = _input.TranscriptWidth;
        capture.Write(renderable);
        var text = writer.ToString().Replace("\r\n", "\n").TrimEnd('\n');
        _renderer.Stop();
        foreach (var line in text.Split('\n'))
            _renderer.WriteLine(line);
    }

    private void Persist()
    {
        try { _store?.Save(_agent.Tree); }
        catch { /* persistence must never break the TUI */ }
    }

    /// <summary>
    /// Streams model output one visual line at a time: completed lines are
    /// committed to the transcript buffer, so word wrapping is stable while
    /// only the current line is transient. Fenced code gets a cyberpink
    /// digital-rain gutter while it is arriving, then settles into a quiet
    /// static gutter. Reasoning renders dim teal and content in the light
    /// neutral colour.
    /// </summary>
    private sealed class DeltaRenderer
    {
        private enum State { Idle, Stream, Thinking, CodeActivity }

        private readonly object _io;
        private readonly BottomInputArea _viewport;
        private readonly AssistantTextFormatter _assistant = new();
        private readonly MatrixCodeAnimator _matrix = new();
        private readonly SmoothStreamBuffer _smoothBuffer = new();
        private State _state;
        private string _tail = string.Empty;
        private IReadOnlyList<string> _animated = Array.Empty<string>();
        private int _lastWidth = -1;
        private int _codeFrame;

        public bool HasPendingStream
        {
            get
            {
                lock (_io) return _smoothBuffer.HasPending;
            }
        }

        private static bool SmoothStreamingEnabled()
        {
            if (!TerminalTheme.Enabled) return false;
            var noSmooth = Environment.GetEnvironmentVariable("NOAH_NO_SMOOTH_STREAM")
                ?? Environment.GetEnvironmentVariable("IRL_NO_SMOOTH_STREAM");
            if (string.Equals(noSmooth, "1", StringComparison.Ordinal)) return false;
            var smooth = Environment.GetEnvironmentVariable("NOAH_SMOOTH_STREAM")
                ?? Environment.GetEnvironmentVariable("IRL_SMOOTH_STREAM");
            if (string.Equals(smooth, "0", StringComparison.Ordinal)) return false;
            return true;
        }

        public DeltaRenderer(object consoleLock, BottomInputArea viewport)
        {
            _io = consoleLock;
            _viewport = viewport;
        }

        private static int Width
        {
            get
            {
                try { return Console.WindowWidth > 0 ? Console.WindowWidth : 80; }
                catch { return 80; }
            }
        }

        private int WrapWidth => Math.Max(1, Math.Min(104, _viewport.TranscriptWidth));

        private static string Reset => TerminalTheme.Reset;

        public void BeginAssistant()
        {
            lock (_io)
            {
                _smoothBuffer.Clear();
                _assistant.Reset();
                _matrix.Reset();
                _codeFrame = 0;
            }
        }

        public void BeginCodeActivity(string modelArguments)
        {
            lock (_io)
            {
                Stop();
                if (!_viewport.Enabled || !CodeAnimationEnabled()) return;
                _matrix.Reset();
                _matrix.Capture(modelArguments);
                _codeFrame = 0;
                _state = State.CodeActivity;
                Redraw('\u258d');
            }
        }

        public void AppendCodeActivity(string modelArguments)
        {
            lock (_io)
            {
                if (!_viewport.Enabled || !CodeAnimationEnabled()) return;
                if (_state != State.CodeActivity)
                {
                    Stop();
                    _matrix.Reset();
                    _codeFrame = 0;
                    _state = State.CodeActivity;
                }
                _matrix.Capture(modelArguments);
                Redraw('\u258d');
            }
        }

        public void WriteAssistant(string text)
        {
            lock (_io)
            {
                Stop();
                _assistant.Reset();
                var output = new List<string>();
                foreach (var line in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
                    foreach (var row in _assistant.RenderLine(line, WrapWidth))
                        output.Add(row);
                WriteRows(output);
            }
        }

        public void Append(string text, bool thinking)
        {
            lock (_io)
            {
                if (!thinking) _matrix.Capture(text);

                if (!SmoothStreamingEnabled())
                {
                    if (_state is State.Stream or State.Thinking && thinking == (_state == State.Thinking))
                    {
                        _tail += text;
                        Process();
                        Redraw('\u258d');
                        return;
                    }

                    if (_state != State.Idle) CommitTail();
                    _state = thinking ? State.Thinking : State.Stream;
                    _tail = text;
                    Process();
                    Redraw('\u258d');
                    return;
                }

                if (_state != State.Idle && _state is State.Stream or State.Thinking && thinking != (_state == State.Thinking))
                {
                    var flush = _smoothBuffer.Flush();
                    if (flush.Length > 0)
                    {
                        _tail += flush;
                        Process();
                    }
                    CommitTail();
                }

                _state = thinking ? State.Thinking : State.Stream;
                _smoothBuffer.Enqueue(text);

                if (_tail.Length == 0 && _smoothBuffer.HasPending)
                {
                    _tail += _smoothBuffer.DequeueAdaptive();
                    Process();
                    Redraw('\u258d');
                }
            }
        }

        public void Stop()
        {
            lock (_io)
            {
                if (_state == State.Idle) return;

                var remaining = _smoothBuffer.Flush();
                if (remaining.Length > 0)
                {
                    _tail += remaining;
                    Process();
                }

                if (_state == State.CodeActivity) EraseAnimated();
                else if (_tail.Length > 0) CommitLine(_tail);
                else EraseAnimated();
                _state = State.Idle;
                _tail = string.Empty;
                _animated = Array.Empty<string>();
            }
        }

        public void Write(string text)
        {
            lock (_io)
            {
                Stop();
                if (_viewport.Enabled) _viewport.SetTranscriptTail(TextLayout.Wrap(text, WrapWidth));
                else Console.Write(text);
            }
        }

        public void WriteLine(string text)
        {
            lock (_io)
            {
                Stop();
                WriteRows(TextLayout.Wrap(text, WrapWidth));
            }
        }

        /// <summary>
        /// Adds an informational tool message without ending an active code-review
        /// animation. The tool result remains responsible for settling the tail.
        /// </summary>
        public void WriteLinePreservingCodeActivity(string text)
        {
            lock (_io)
            {
                if (_state == State.CodeActivity && _viewport.Enabled)
                {
                    _viewport.AppendTranscriptLines(TextLayout.Wrap(text, WrapWidth));
                    return;
                }

                Stop();
                WriteRows(TextLayout.Wrap(text, WrapWidth));
            }
        }

        public void Tick(char blockCursor)
        {
            lock (_io)
            {
                if (_state == State.Idle) return;

                if (_smoothBuffer.HasPending)
                {
                    var chunk = _smoothBuffer.DequeueAdaptive();
                    if (chunk.Length > 0)
                    {
                        _tail += chunk;
                        Process();
                    }
                }

                if (Width != _lastWidth) Process();
                _codeFrame++;
                Redraw(blockCursor);
            }
        }

        /// <summary>
        /// Commits complete lines (explicit newlines and word/width overflow) so
        /// only the uncommitted tail is animated. This keeps the redraw region
        /// bounded regardless of message length.
        /// </summary>
        private void Process()
        {
            var width = WrapWidth;
            while (true)
            {
                var newline = _tail.IndexOf('\n');
                if (newline >= 0)
                {
                    CommitLine(_tail[..newline]);
                    _tail = _tail[(newline + 1)..];
                    continue;
                }

                if (TextLayout.VisibleWidth(_tail) > width)
                {
                    var breakAt = TextLayout.BreakIndex(_tail, width);
                    CommitLine(_tail[..breakAt].TrimEnd());
                    _tail = _tail[breakAt..].TrimStart();
                    continue;
                }

                break;
            }
        }

        private void CommitTail()
        {
            if (_tail.Length > 0) CommitLine(_tail);
            else EraseAnimated();
            _tail = string.Empty;
        }

        private void CommitLine(string text)
        {
            IReadOnlyList<string> rows;
            if (_state == State.Stream)
            {
                rows = _assistant.RenderLine(text, WrapWidth);
            }
            else
            {
                rows = TextLayout.Wrap(text, WrapWidth)
                    .Select(row => Color() + row + Reset)
                    .ToArray();
            }

            if (_viewport.Enabled)
                _viewport.CommitTranscriptLines(rows);
            else
            {
                EraseAnimated();
                foreach (var row in rows) Console.WriteLine(row);
            }
            _animated = Array.Empty<string>();
        }

        private void Redraw(char cursor)
        {
            // The full-screen viewport replaces its transient tail atomically.
            // The plain terminal renderer must erase the old cursor rows first.
            if (!_viewport.Enabled) EraseAnimated();
            if (_state == State.CodeActivity)
            {
                var activity = _matrix.Render(WrapWidth, height: 3, _codeFrame);
                if (_viewport.Enabled) _viewport.SetTranscriptTail(activity);
                else Console.Write(string.Join('\n', activity) + Reset);
                _animated = activity;
                _lastWidth = Width;
                return;
            }

            var animateCode = _state == State.Stream
                              && CodeAnimationEnabled()
                              && _assistant.IsCodeLine(_tail);
            var rows = _state == State.Stream
                ? _assistant.RenderLine(
                    _tail,
                    WrapWidth,
                    updateState: false,
                    animationFrame: animateCode ? _codeFrame : -1)
                : TextLayout.Wrap(_tail, WrapWidth);
            var displayed = rows.ToArray();
            if (animateCode)
                displayed = _matrix.Render(WrapWidth, height: 3, _codeFrame).Concat(displayed).ToArray();
            if (displayed.Length == 0) displayed = new[] { string.Empty };
            var suffix = new StringBuilder(" ");
            suffix.Append(cursor);
            displayed[^1] += suffix;
            if (_state == State.Thinking)
                displayed = displayed.Select(row => Color() + row + Reset).ToArray();

            if (_viewport.Enabled)
                _viewport.SetTranscriptTail(displayed);
            else
                Console.Write(string.Join('\n', displayed) + Reset);
            _animated = displayed;
            _lastWidth = Width;
        }

        private string Color() => _state == State.Thinking
            ? TerminalTheme.Dim + TerminalTheme.Teal
            : TerminalTheme.Neutral;

        private static bool CodeAnimationEnabled()
        {
            if (!TerminalTheme.Enabled) return false;
            var noAnim = Environment.GetEnvironmentVariable("NOAH_NO_CODE_ANIMATION")
                ?? Environment.GetEnvironmentVariable("IRL_NO_CODE_ANIMATION");
            return !string.Equals(noAnim, "1", StringComparison.Ordinal);
        }

        private void EraseAnimated()
        {
            if (_animated.Count == 0) return;
            if (_viewport.Enabled)
            {
                _viewport.ClearTranscriptTail();
                _animated = Array.Empty<string>();
                return;
            }
            var rows = _animated.Count;
            Console.Write('\r');
            if (rows > 1) Console.Write($"\u001b[{rows - 1}A");
            for (var i = 0; i < rows; i++)
            {
                Console.Write("\u001b[2K");
                if (i < rows - 1) Console.Write("\u001b[1B");
            }
            if (rows > 1) Console.Write($"\u001b[{rows - 1}A");
            Console.Write('\r');
            _animated = Array.Empty<string>();
        }

        private void WriteRows(IEnumerable<string> rows)
        {
            var output = rows.ToArray();
            if (_viewport.Enabled) _viewport.AppendTranscriptLines(output);
            else foreach (var row in output) Console.WriteLine(row);
        }
    }
}

internal sealed class TuiExitException : Exception
{
}

/// <summary>
/// Builds Spectre markup for a session-tree node. Dynamic text is escaped so a
/// branch label containing brackets cannot be mistaken for a markup tag, and
/// the tree never receives raw ANSI codes (Spectre would parse those as tags).
/// </summary>
internal static class TreeText
{
    public static string Label(Guid id, int messageCount, string? branchLabel, bool current)
    {
        var marker = current ? "[green]\u25cf[/] " : string.Empty;
        var plain = branchLabel is null
            ? $"{id:N} ({messageCount} msgs)"
            : $"{id:N} [{branchLabel}] ({messageCount} msgs)";
        return marker + Markup.Escape(plain);
    }
}

internal static class HelpText
{
    public static Table Table()
    {
        var table = new Table { Border = TableBorder.Rounded };
        table.AddColumn(new TableColumn("[bold]command[/]"));
        table.AddColumn(new TableColumn("[bold]meaning[/]"));
        foreach (var command in SlashCommands.All)
        {
            var usage = "/" + command.Name;
            if (command.Arguments.Length > 0) usage += " " + command.Arguments;
            table.AddRow(Escape(usage), command.Description);
        }
        return table;
    }

    private static string Escape(string value) => value.Replace("[", "[[").Replace("]", "]]");
}
