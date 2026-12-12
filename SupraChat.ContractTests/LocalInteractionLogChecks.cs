using SupraChat.Core;

internal static class LocalInteractionLogChecks
{
    internal static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), $"suprachat-interaction-log-test-{Guid.NewGuid():N}");
        try
        {
            var log = new LocalInteractionLog(root);
            Check((await log.ListAsync()).Items.Count == 0 && !Directory.Exists(root),
                "reading the log does not create files");
            var mainSession = Guid.NewGuid().ToString("N");
            var web = new SavedInteraction(Guid.NewGuid(), DateTimeOffset.UtcNow, mainSession, "Fixture cowork",
                InteractionSurface.WebUi, InteractionPurpose.Unclassified, null, "Synthetic query 🧪", "Synthetic reply\n2");
            var terminal = new SavedInteraction(Guid.NewGuid(), web.SavedAt.AddSeconds(1),
                Guid.NewGuid().ToString("N"), "Fixture terminal", InteractionSurface.Terminal,
                InteractionPurpose.Cowork, "suprachat#123", "echo fixture", "", true, "ScopeStopped", 1);
            Check(await log.AddAsync(web), "reviewed WebUI exchange saved");
            var attempts = await Task.WhenAll(log.AddAsync(terminal), log.AddAsync(terminal with { Response = "duplicate" }));
            Check(attempts.Count(added => added) == 1, "a terminal command id saves once");
            var reopened = new LocalInteractionLog(root);
            var both = await reopened.ListAsync();
            Check(both is { Unreadable: 0, Items.Count: 2 } && both.Items[1] == web, "exact text survives reopening");
            Check(both.Items[0] is { Purpose: InteractionPurpose.Cowork, WorkItem: "suprachat#123", ResponsePartial: true,
                TerminalExitCode: 1 } && both.Items[0].SessionId != mainSession, "terminal origin and grouping remain attached");
            Check(!await reopened.AddAsync(terminal with { Prompt = "different command" }), "duplicate command cannot replace text");
            await reopened.SetPurposeAsync(web.Id, InteractionPurpose.Cowork, "  workset#4  ");
            var reclassified = (await log.ListAsync()).Items.Single(item => item.Id == web.Id);
            Check(reclassified == web with { Purpose = InteractionPurpose.Cowork, WorkItem = "workset#4" },
                "reclassification preserves content, origin, id, and saved date");
            bool refused = false;
            try { await log.AddAsync(web with { Id = Guid.NewGuid(), Response = " " }); }
            catch (ArgumentException) { refused = true; }
            Check(refused, "an incomplete WebUI pair cannot become a saved exchange");
            await File.WriteAllTextAsync(Path.Combine(root, $"{Guid.NewGuid():N}.json"), "{");
            await File.WriteAllTextAsync(Path.Combine(root, $"{Guid.NewGuid():N}.json"), """{"schema":"future"}""");
            await File.WriteAllTextAsync(Path.Combine(root, $".{Guid.NewGuid():N}.tmp"), "interrupted save");
            var recovered = await reopened.ListAsync();
            Check(recovered is { Unreadable: 2, Items.Count: 2 }, "unrecognized and incomplete files leave prior records readable");
            if (!OperatingSystem.IsWindows())
                Check(File.GetUnixFileMode(Path.Combine(root, $"{web.Id:N}.json")) ==
                    (UnixFileMode.UserRead | UnixFileMode.UserWrite), "saved content is owner-readable only");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        Console.WriteLine("LOCAL_INTERACTION_LOG_PASS surfaces=webui,terminal cowork_reclassification=true");
    }

    private static void Check(bool success, string label)
    {
        if (!success) throw new InvalidOperationException(label);
    }
}
