namespace Aim;

internal static class ProseDiff
{
    public sealed class Note
    {
        public required string Label { get; init; }
        public required bool Ok { get; init; }
        public string Text { get; init; } = "";
        public string Error { get; init; } = "";
        public bool Deferred { get; init; }
    }

    public static async Task<IReadOnlyList<Note>> CollectAsync(
        IReadOnlyList<ReviewGroup> groups,
        int concurrency,
        int tokenBudget,
        Func<ReviewGroup, CancellationToken, Task<string>> call,
        CancellationToken cancellationToken)
    {
        var selection = ReviewDiffPlanner.SelectForBudget(groups, tokenBudget);
        var notes = new Note[groups.Count];
        var position = new Dictionary<ReviewGroup, int>();
        for (var i = 0; i < groups.Count; i++)
            position[groups[i]] = i;

        foreach (var group in selection.Deferred)
        {
            notes[position[group]] = new Note
            {
                Label = group.Label,
                Ok = false,
                Deferred = true,
                Error = "not sent because the token budget was reached"
            };
        }

        var limit = concurrency < 1 ? 1 : Math.Min(concurrency, ReviewParallelLimits.MaxConcurrency);
        using var gate = new SemaphoreSlim(limit);
        var running = new List<Task>(selection.Selected.Count);
        foreach (var group in selection.Selected)
        {
            await gate.WaitAsync(cancellationToken);
            var index = position[group];
            running.Add(CallOneAsync(index, group, call, notes, gate, cancellationToken));
        }

        await Task.WhenAll(running);
        return notes;
    }

    public static async Task<(bool ok, string text, string error)> ComposeAsync(
        LoadedDiff loaded,
        string singlePrompt,
        Func<ReviewGroup, string> groupPrompt,
        Func<IReadOnlyList<Note>, string> synthesisPrompt,
        Func<string, CancellationToken, Task<string>> complete,
        int concurrency,
        int tokenBudget,
        TextWriter log,
        CancellationToken cancellationToken)
    {
        if (!loaded.IsMultiGroup)
        {
            var text = await complete(singlePrompt, cancellationToken);
            if (string.IsNullOrWhiteSpace(text))
                return (false, "", "The model returned an empty response.");

            return (true, text, "");
        }

        var plan = loaded.Plan!;
        log.WriteLine(
            $"This diff is split into {plan.Groups.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)} groups. Notes stay internal. The printed document is one write-up.");
        var notes = await CollectAsync(
            plan.Groups,
            concurrency,
            tokenBudget,
            (group, ct) => complete(groupPrompt(group), ct),
            cancellationToken);

        var ok = 0;
        foreach (var note in notes)
        {
            if (note is null)
                continue;
            if (note.Ok)
            {
                ok++;
                continue;
            }

            var reason = note.Deferred
                ? note.Error
                : $"failed: {note.Error}";
            log.WriteLine($"Warning: Group {note.Label} {reason}.");
        }

        if (ok == 0)
            return (false, "", "No diff group could be summarized, so there is no document to write.");

        var document = await complete(synthesisPrompt(notes), cancellationToken);
        if (string.IsNullOrWhiteSpace(document))
            return (false, "", "The model returned an empty document.");

        return (true, document, "");
    }

    private static async Task CallOneAsync(
        int index,
        ReviewGroup group,
        Func<ReviewGroup, CancellationToken, Task<string>> call,
        Note?[] notes,
        SemaphoreSlim gate,
        CancellationToken cancellationToken)
    {
        try
        {
            var text = await call(group, cancellationToken);
            notes[index] = new Note
            {
                Label = group.Label,
                Ok = !string.IsNullOrWhiteSpace(text),
                Text = text?.Trim() ?? "",
                Error = string.IsNullOrWhiteSpace(text) ? "the model returned an empty response" : ""
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            notes[index] = new Note
            {
                Label = group.Label,
                Ok = false,
                Error = "timed out"
            };
        }
        catch (Exception ex)
        {
            notes[index] = new Note
            {
                Label = group.Label,
                Ok = false,
                Error = ex.Message
            };
        }
        finally
        {
            gate.Release();
        }
    }
}
