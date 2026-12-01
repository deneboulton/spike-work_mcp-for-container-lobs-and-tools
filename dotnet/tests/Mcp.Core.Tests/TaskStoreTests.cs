using Mcp.Core.Bridge;
using Microsoft.Extensions.Time.Testing;
using Platform.Core.Bridge;
using static Platform.Core.Tests.TestHelpers;

namespace Mcp.Core.Tests;

/// <summary>
/// The durable task store's lifecycle, cancellation and retention semantics. Time is a
/// <see cref="FakeTimeProvider"/> so the retention sweep is deterministic rather than a
/// sleep race.
/// </summary>
public class TaskStoreTests
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(5);

    private static (InMemoryTaskStore Store, FakeTimeProvider Time) NewStore()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        return (new InMemoryTaskStore(time, Retention), time);
    }

    [Fact]
    public void Create_starts_a_working_task_that_is_retrievable()
    {
        var (store, _) = NewStore();
        var record = store.Create("t1", "sess-1", ttl: null);

        Assert.Equal(TaskState.Working, record.State);
        Assert.False(record.IsTerminal);
        Assert.Equal("t1", store.Get("t1")!.TaskId);
        Assert.Equal("sess-1", store.Get("t1")!.SessionId);
    }

    [Fact]
    public void A_task_records_its_owner_and_keeps_it_through_every_transition()
    {
        var (store, _) = NewStore();
        Assert.Null(store.Create("open", "", null).Owner);
        Assert.Equal("0a1b2c3d", store.Create("t1", "", null, owner: "0a1b2c3d").Owner);
        store.UpdateStatus("t1", TaskState.Working, "note");
        Assert.Equal("0a1b2c3d", store.Get("t1")!.Owner);
        store.StoreResult("t1", TaskState.Completed, System.Text.Json.JsonDocument.Parse("{}").RootElement);
        Assert.Equal("0a1b2c3d", store.Get("t1")!.Owner);
    }

    [Fact]
    public void Get_and_result_are_session_scoped()
    {
        var (store, _) = NewStore();
        store.Create("t1", "sess-1", null);

        // The owning session sees it; another session does not (tasks are per-client).
        Assert.NotNull(store.Get("t1", "sess-1"));
        Assert.Null(store.Get("t1", "sess-2"));
    }

    [Fact]
    public void StoreResult_settles_the_task_and_keeps_the_payload()
    {
        var (store, _) = NewStore();
        store.Create("t1", "sess-1", null);

        var terminal = store.StoreResult("t1", TaskState.Completed, JsonOf("""{ "status": "FILLED" }"""));

        Assert.Equal(TaskState.Completed, terminal!.State);
        Assert.True(terminal.IsTerminal);
        Assert.NotNull(terminal.TerminalAt);
        Assert.Equal("FILLED", store.GetResult("t1")!.Value.GetProperty("status").GetString());
    }

    [Fact]
    public void Cancel_marks_the_task_cancelled_and_terminal()
    {
        var (store, _) = NewStore();
        store.Create("t1", "sess-1", null);

        var cancelled = store.Cancel("t1");

        Assert.Equal(TaskState.Cancelled, cancelled!.State);
        Assert.True(cancelled.IsTerminal);
        Assert.NotNull(cancelled.TerminalAt);
    }

    [Fact]
    public void A_late_result_never_overwrites_a_cancelled_terminal()
    {
        var (store, _) = NewStore();
        store.Create("t1", "sess-1", null);
        store.Cancel("t1");

        // The executor's work finished after the cancel raced ahead — it must not revive
        // the task as Completed.
        var after = store.StoreResult("t1", TaskState.Completed, JsonOf("""{ "status": "FILLED" }"""));
        Assert.Equal(TaskState.Cancelled, after!.State);
    }

    [Theory]
    [InlineData(TaskState.Completed, TaskState.Failed)]
    [InlineData(TaskState.Failed, TaskState.Completed)]
    public void The_first_settlement_wins_and_a_second_result_never_overwrites_it(TaskState first, TaskState second)
    {
        var (store, _) = NewStore();
        store.Create("t1", "sess-1", null);
        store.StoreResult("t1", first, JsonOf("""{ "attempt": 1 }"""));

        // A client polling tasks/get must never see a settled task change its answer: the
        // terminal record is the one the client may already have acted on.
        var after = store.StoreResult("t1", second, JsonOf("""{ "attempt": 2 }"""));

        Assert.Equal(first, after!.State);
        Assert.Equal(1, store.GetResult("t1")!.Value.GetProperty("attempt").GetInt32());
    }

    [Fact]
    public void Retention_sweep_drops_terminal_tasks_after_the_window_but_keeps_working_ones()
    {
        var (store, time) = NewStore();
        store.Create("done", "sess-1", null);
        store.Create("busy", "sess-1", null);
        store.StoreResult("done", TaskState.Completed, JsonOf("{}"));

        // Just before the window elapses: nothing swept, the terminal task is still readable.
        time.Advance(Retention - TimeSpan.FromSeconds(1));
        Assert.Equal(0, store.SweepExpired());
        Assert.NotNull(store.Get("done"));

        // Past the window: the terminal task is swept; the still-working one is untouched.
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1, store.SweepExpired());
        Assert.Null(store.Get("done"));
        Assert.NotNull(store.Get("busy"));
    }

    [Fact]
    public void List_returns_a_sessions_tasks_in_creation_order()
    {
        var (store, time) = NewStore();
        store.Create("t1", "sess-1", null);
        time.Advance(TimeSpan.FromSeconds(1));
        store.Create("t2", "sess-1", null);
        store.Create("other", "sess-2", null);

        Assert.Equal(["t1", "t2"], store.List("sess-1").Select(r => r.TaskId));
        Assert.Equal(["other"], store.List("sess-2").Select(r => r.TaskId));
    }
}
