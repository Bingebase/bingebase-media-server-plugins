// Bingebase media server plugins. GPL-3.0-only.
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Bingebase.MediaServers.Core.Tests;

public class LinkSummaryTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeClock _clock = new(Make.Now);

    public void Dispose() => _dir.Dispose();

    private static LinkRecord Linked(ImportSummary? last = null, bool fullDone = true) => new()
    {
        ServerUserId = Make.UserId,
        Token = Make.Token,
        AccountDisplayName = "anna",
        FullImportDone = fullDone,
        LastImport = last,
    };

    [Fact]
    public void A_finished_import_says_what_was_imported_and_what_was_left_out()
    {
        var last = new ImportSummary { Imported = 12, Unmatched = 3, NoIds = 2, Skipped = 4, Unaired = 1, Failed = 1 };

        Assert.Equal(
            "Linked to anna. Imported 12 plays, 3 not matched, 2 skipped for having no ids (identify them in the library), 4 already on Bingebase, 1 not aired yet, 1 failed on Bingebase (press Send plays now to try again).",
            LinkSummary.Describe(Linked(last), null, false, 0));
        Assert.Equal("Linked to anna. Imported 1 play.", LinkSummary.Describe(Linked(new ImportSummary { Imported = 1 }), null, false, 0));
        Assert.Equal("Linked to anna. No played items to import.", LinkSummary.Describe(Linked(new ImportSummary()), null, false, 0));
        Assert.Equal(
            "Linked to anna. No new plays to import: 1 skipped for having no ids (identify them in the library), 2 already on Bingebase.",
            LinkSummary.Describe(Linked(new ImportSummary { NoIds = 1, Skipped = 2 }), null, false, 0));
    }

    [Fact]
    public void Running_waiting_paused_and_stopped_imports_each_say_what_happens_next()
    {
        Assert.Equal("Linked to anna. Importing played items now.", LinkSummary.Describe(Linked(new ImportSummary { Imported = 5 }), null, true, 0));
        Assert.Equal("Linked to anna. The import of played items starts shortly.", LinkSummary.Describe(Linked(fullDone: false), null, false, 0));
        Assert.Equal(
            "Linked to anna. The last import stopped (conflict x). It is tried again within 6 hours, or press Send plays now.",
            LinkSummary.Describe(Linked(new ImportSummary { Outcome = ImportSummary.OutcomeStopped, Reason = "conflict x" }), null, false, 0));
        Assert.Equal(
            "Linked to anna. The import is paused on Bingebase: resume it there and it continues.",
            LinkSummary.Describe(Linked(new ImportSummary { Outcome = ImportSummary.OutcomePaused }), null, false, 0));

        var paused = Linked(new ImportSummary { Imported = 3 });
        paused.ServerPaused = true;
        Assert.Equal("Linked to anna. Sending is paused on Bingebase: resume it there. 2 plays waiting to send.", LinkSummary.Describe(paused, null, false, 2));
    }

    [Fact]
    public void Not_linked_states_say_what_to_press()
    {
        Assert.Equal("Not linked.", LinkSummary.Describe(null, null, false, 0));
        Assert.Equal("Not linked yet: enter the code below at Bingebase and allow it.", LinkSummary.Describe(null, new PairingStatus { State = PairingState.WaitingForApproval }, false, 0));
        Assert.Equal("Linking was declined on Bingebase. Press Link to try again.", LinkSummary.Describe(null, new PairingStatus { State = PairingState.Denied }, false, 0));
        Assert.Equal("The code ran out before it was used. Press Link for a new one.", LinkSummary.Describe(null, new PairingStatus { State = PairingState.Expired }, false, 0));
        Assert.Equal("Bingebase is not reachable.", LinkSummary.Describe(null, new PairingStatus { State = PairingState.Failed, Message = "Bingebase is not reachable." }, false, 0));
        Assert.Equal("Unlinked on Bingebase. Press Link to link again.", LinkSummary.Describe(new LinkRecord { Problem = Wire.ErrorLinkRevoked }, null, false, 0));
        Assert.Equal("Bingebase no longer accepts this link. Press Link to link again.", LinkSummary.Describe(new LinkRecord { Problem = "invalid_token" }, null, false, 0));
    }

    [Fact]
    public void The_summary_counts_come_from_the_run_and_items_without_ids_add_up()
    {
        var result = new ImportRunResult { Outcome = ImportOutcome.Completed, Imported = 7, Skipped = 1, Unmatched = 2, Invalid = 1, Unaired = 1, ItemsNotSendable = 3, ItemsFailed = 1 };

        var summary = ImportSummary.From(result, Make.Now)!;

        Assert.Equal(ImportSummary.OutcomeCompleted, summary.Outcome);
        Assert.Equal(7, summary.Imported);
        Assert.Equal(4, summary.NoIds);
        Assert.Equal(1, summary.Failed);
        Assert.Null(ImportSummary.From(new ImportRunResult { Outcome = ImportOutcome.NotLinked }, Make.Now));
    }

    [Fact]
    public void The_last_import_survives_a_restart_and_a_new_link_clears_it()
    {
        var links = Make.LinkedStore(_dir.Path, _clock);
        links.Update(Make.UserId, l => l.LastImport = new ImportSummary { Imported = 9, Unmatched = 2, FinishedAtUtc = Make.Now });

        var reloaded = new LinkStore(_dir.Path, null, _clock).Get(Make.UserId)!;

        Assert.Equal(9, reloaded.LastImport!.Imported);
        Assert.Equal(2, reloaded.LastImport.Unmatched);
        Assert.Equal(Make.Now, reloaded.LastImport.FinishedAtUtc);
    }
}

public class ImportCoordinatorTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeClock _clock = new(Make.Now);

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task A_started_import_shows_as_running_until_it_ends_then_its_result_is_kept()
    {
        var links = Make.LinkedStore(_dir.Path, _clock);
        var release = new TaskCompletionSource<bool>();
        var flushed = false;
        var coordinator = new ImportCoordinator(
            async (_, _) =>
            {
                await release.Task;
                return new ImportRunResult { Outcome = ImportOutcome.Completed, Imported = 4, Unmatched = 1 };
            },
            _ => { flushed = true; return Task.CompletedTask; },
            links,
            _clock);

        var run = coordinator.Start(Make.UserId.ToUpperInvariant());

        Assert.True(coordinator.IsRunning(Make.UserId));
        release.SetResult(true);
        await run.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(flushed);
        Assert.False(coordinator.IsRunning(Make.UserId));
        Assert.Equal(4, links.Get(Make.UserId)!.LastImport!.Imported);
        Assert.Equal("Linked to " + links.Get(Make.UserId)!.AccountDisplayName + ". Imported 4 plays, 1 not matched.", LinkSummary.Describe(links.Get(Make.UserId), null, false, 0));
    }

    [Fact]
    public async Task A_second_run_for_the_same_user_does_not_start_while_one_runs()
    {
        var links = Make.LinkedStore(_dir.Path, _clock);
        var release = new TaskCompletionSource<bool>();
        var runs = 0;
        var coordinator = new ImportCoordinator(
            async (_, _) =>
            {
                Interlocked.Increment(ref runs);
                await release.Task;
                return new ImportRunResult { Outcome = ImportOutcome.Completed };
            },
            _ => Task.CompletedTask,
            links,
            _clock);

        var first = coordinator.RunAsync(Make.UserId, CancellationToken.None);
        var second = await coordinator.RunAsync(Make.UserId, CancellationToken.None);
        release.SetResult(true);
        await first;

        Assert.Null(second);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task After_a_restart_a_cut_off_catch_up_goes_on_once_for_each_user_it_left_unfinished()
    {
        const string Held = "11111111111111111111111111111111";
        const string Begun = "22222222222222222222222222222222";
        const string Done = "33333333333333333333333333333333";
        var links = Make.LinkedStore(_dir.Path, _clock, Held);
        links.SaveLink(Begun, "bert", new DeviceTokenAnswer(Make.Token + "b", 183, "Bert"));
        links.SaveLink(Done, "cleo", new DeviceTokenAnswer(Make.Token + "c", 184, "Cleo"));
        links.Update(Held, l => { l.PendingBatchId = "batch-1"; l.PendingCursor = "since|2026-12-11T00:00:00.000Z|500"; l.RunStartedAtUtc = _clock.UtcNow; });
        links.Update(Begun, l => { l.RunStartedAtUtc = _clock.UtcNow; l.ImportCursor = "since|2026-12-11T00:00:00.000Z|500"; });
        links.Update(Done, l => l.FullImportDone = true);
        var release = new TaskCompletionSource<bool>();
        var runs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var flushes = 0;
        var coordinator = new ImportCoordinator(
            async (user, _) =>
            {
                runs.Enqueue(user);
                await release.Task;
                return new ImportRunResult { Outcome = ImportOutcome.Completed };
            },
            _ => { Interlocked.Increment(ref flushes); return Task.CompletedTask; },
            links,
            _clock);

        // The scheduled catch-up already runs Bert's import when start-up comes: no second run.
        var scheduled = coordinator.RunAsync(Begun, CancellationToken.None);
        var started = coordinator.ResumeUnfinishedOnce();
        Assert.Equal(new[] { Held, Begun }, started.OrderBy(u => u));
        Assert.Empty(coordinator.ResumeUnfinishedOnce()); // once only
        for (var i = 0; i < 100 && runs.Count < 2; i++)
        {
            await Task.Delay(10);
        }

        Assert.True(coordinator.IsRunning(Held));
        release.SetResult(true);
        await scheduled;
        for (var i = 0; i < 100 && (coordinator.IsRunning(Held) || coordinator.IsRunning(Begun)); i++)
        {
            await Task.Delay(10);
        }

        Assert.Equal(new[] { Held, Begun }, runs.OrderBy(u => u)); // Bert once (the scheduled run), Anna once, Cleo never
        Assert.Equal(2, flushes);
    }

    [Fact]
    public void A_run_begun_after_the_start_is_not_taken_for_one_a_restart_cut_off()
    {
        // A user linked shortly after the server started: the first import is going when the
        // start-up check comes (30 seconds after start on Emby). It was not cut off by a restart.
        var links = Make.LinkedStore(_dir.Path, _clock);
        var log = new MemoryLogger();
        var coordinator = new ImportCoordinator((_, _) => throw new InvalidOperationException("must not run"), _ => Task.CompletedTask, links, _clock, log);
        _clock.Advance(TimeSpan.FromSeconds(26));
        links.Update(Make.UserId, l => { l.RunStartedAtUtc = _clock.UtcNow; l.PendingBatchId = "batch-1"; });

        Assert.Empty(coordinator.ResumeUnfinishedOnce());
        Assert.DoesNotContain(log.Lines, line => line.Contains("cut off by a restart"));
    }

    [Fact]
    public void While_sync_is_paused_start_up_resumes_nothing()
    {
        var links = Make.LinkedStore(_dir.Path, _clock);
        links.Update(Make.UserId, l => l.PendingBatchId = "batch-1");
        var paused = new ImportCoordinator((_, _) => throw new InvalidOperationException("must not run"), _ => Task.CompletedTask, links, _clock, null, () => true);

        Assert.Empty(paused.ResumeUnfinishedOnce());
    }

    [Fact]
    public async Task Paused_sync_runs_nothing_and_a_failed_start_ends_the_running_state()
    {
        var links = Make.LinkedStore(_dir.Path, _clock);
        var paused = new ImportCoordinator((_, _) => throw new InvalidOperationException("must not run"), _ => Task.CompletedTask, links, _clock, null, () => true);
        Assert.Null(await paused.RunAsync(Make.UserId, CancellationToken.None));

        var failing = new ImportCoordinator((_, _) => Task.FromResult(new ImportRunResult()), _ => throw new HttpRequestException("down"), links, _clock);
        await failing.Start(Make.UserId).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(failing.IsRunning(Make.UserId));
    }
}
