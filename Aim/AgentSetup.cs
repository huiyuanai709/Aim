using System.Globalization;
using OpenAI;

namespace Aim;

internal sealed class AgentSetup
{
    public required ConfigManager.Config Config { get; init; }
    public required bool AgentEnabled { get; init; }
    public required string ApiKey { get; init; }
    public required string Endpoint { get; init; }
    public required string Model { get; init; }
    public required int MaxRounds { get; init; }
    public required int MaxToolChars { get; init; }
    public required TimeSpan NetworkTimeout { get; init; }
    public required int TimeoutMinutes { get; init; }
    public ReviewSkillDiscovery? Skills { get; init; }
    public required IReadOnlyList<string> Notes { get; init; }
}

internal static class AgentSetupResolver
{
    public static bool TryResolve(
        ConfigManager.Config config,
        bool agentEnabled,
        int? maxRoundsCli,
        int timeoutMinutes,
        string? workingDirectory,
        string agentLabel,
        out AgentSetup setup,
        out string error)
    {
        setup = null!;
        var notes = new List<string>();
        if (string.IsNullOrWhiteSpace(config.ApiKey))
        {
            error = "Error: OpenAI API key is required.\nRun 'aim config --set apikey=YOUR_KEY' to save it.";
            return false;
        }

        var model = config.Model?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(model))
        {
            error = "Error: No model configured. Set model.";
            return false;
        }

        if (!ReviewAgentLimits.TryResolveRounds(
                maxRoundsCli,
                config.MaxReviewRounds,
                agentEnabled,
                agentLabel,
                out var maxRounds,
                out var roundsNote,
                out var roundsError))
        {
            error = roundsError;
            return false;
        }

        if (!string.IsNullOrEmpty(roundsNote))
            notes.Add(roundsNote);

        var toolChars = ReviewAgentLimits.ResolveToolChars(config.MaxToolResultChars);
        if (agentEnabled && toolChars != config.MaxToolResultChars)
        {
            notes.Add(
                $"Warning: maxtoolresultchars must be from 1 to {ReviewAgentLimits.MaxToolChars.ToString(CultureInfo.InvariantCulture)}. Using {toolChars.ToString(CultureInfo.InvariantCulture)}.");
        }

        ReviewSkillDiscovery? skills = null;
        if (agentEnabled)
        {
            skills = ReviewSkillPaths.Resolve(workingDirectory ?? Environment.CurrentDirectory, config.SkillsPaths);
            foreach (var note in skills.Notes)
                notes.Add(note);
            if (skills.Directories.Count > 0)
            {
                notes.Add("Skills: " + string.Join(", ", skills.Labels));
                notes.Add(
                    $"Note: Skill scripts (.py, .sh, .js, .cs, .csx) run as your user in the skill directory, with a {SkillScriptRunner.DefaultTimeout.TotalSeconds:0} second timeout. A shebang selects the interpreter. Only use skills you trust.");
            }
        }

        var networkTimeout = ReviewChat.NetworkTimeoutFor(ReviewParallelLimits.CancellationTimeout(timeoutMinutes));
        var endpoint = string.IsNullOrWhiteSpace(config.ApiEndpoint)
            ? "https://api.openai.com/v1"
            : config.ApiEndpoint.Trim();

        setup = new AgentSetup
        {
            Config = config,
            AgentEnabled = agentEnabled,
            ApiKey = config.ApiKey,
            Endpoint = endpoint,
            Model = model,
            MaxRounds = maxRounds,
            MaxToolChars = toolChars,
            NetworkTimeout = networkTimeout,
            TimeoutMinutes = timeoutMinutes,
            Skills = skills,
            Notes = notes
        };
        error = "";
        return true;
    }

    public static OpenAIClient? CreateClient(AgentSetup setup, ApiExchangeLog log) =>
        setup.AgentEnabled ? null : ReviewChat.CreateClient(setup.ApiKey, setup.Endpoint, setup.NetworkTimeout, log);

    public static ReviewAgentRequest CreateRequest(
        AgentSetup setup,
        string workingDirectory,
        string instructions,
        string agentName,
        string description,
        bool nameOnly,
        string? revision,
        TextWriter progress,
        Func<string, bool> isComplete,
        string incompleteContinuation,
        string emptyContinuation,
        ApiExchangeLog? exchange = null)
    {
        return new ReviewAgentRequest
        {
            ApiKey = setup.ApiKey,
            Endpoint = setup.Endpoint,
            Model = setup.Model,
            WorkingDirectory = workingDirectory,
            MaxRounds = setup.MaxRounds,
            MaxToolChars = setup.MaxToolChars,
            NameOnly = nameOnly,
            Revision = revision,
            Progress = progress,
            SkillDirectories = setup.Skills?.Directories ?? [],
            NetworkTimeout = setup.NetworkTimeout,
            Exchange = exchange,
            Instructions = instructions,
            AgentName = agentName,
            Description = description,
            IsComplete = isComplete,
            IncompleteContinuation = incompleteContinuation,
            EmptyContinuation = emptyContinuation,
            ContinuingStatus = " Continuing."
        };
    }
}
