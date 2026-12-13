// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Wires the real KLARA dry run, send and administration services with the real HTTP adapter against the in-memory
/// KLARA fake, and with in-memory repositories whose unit of work behaves like the database where it matters: staged
/// rows become visible only on CompleteAsync, and a second blocking ledger row for the same person, month and code is
/// refused there with a duplicate DatabaseUpdateException (the partial unique index). Events records commit and POST
/// order; CommittedStateAtPost records the ledger state that was committed when each POST left.
/// </summary>

using System.Text.Json;
using Klacks.Api.Application.Constants;
using Klacks.Api.Application.DTOs.Exports;
using Klacks.Api.Application.DTOs.Exports.Klara;
using Klacks.Api.Application.Interfaces.Exports;
using Klacks.Api.Application.Interfaces.Exports.Klara;
using Klacks.Api.Application.Services.Exports.Klara;
using Klacks.Api.Domain.Exceptions;
using Klacks.Api.Domain.Models.Exports.Klara;
using Klacks.Api.Domain.Models.Exports.Payroll;
using static Klacks.UnitTest.Application.Services.Exports.Klara.KlaraTestKit;

namespace Klacks.UnitTest.Application.Services.Exports.Klara;

public sealed class KlaraConnectorHarness : IDisposable
{
    public KlaraConnectorHarness(params PayrollEmployee[] employees)
    {
        Employees = employees.ToList();
        Store = KlaraTestKit.Store();
        Gate.CheckAsync(Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<IReadOnlyCollection<Guid>?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Completeness);
        Loader.LoadAsync(Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<IReadOnlyCollection<Guid>?>(), Arg.Any<CancellationToken>())
            .Returns(_ => new PayrollExportData { Employees = Employees });
        ExportLogItems.GetLatestItemsAsync(
                Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<string>(), Arg.Any<IReadOnlyCollection<Guid>?>(), Arg.Any<CancellationToken>())
            .Returns(_ => CsvExports);
        Clients.GetDisplayNamesAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(_ => new Dictionary<Guid, string>());
        Ledger = new FakeLedger(this);
        Runs = new FakeRuns(this);
        UnitOfWork = new FakeUnitOfWork(this);
        Server.BeforePost = _ =>
        {
            Events.Add("post");
            CommittedStateAtPost.Add(Ledger.Committed.Values.Select(e => e.State).ToList());
        };
    }

    public List<PayrollEmployee> Employees { get; }

    public FakeKlaraServer Server { get; } = new();

    public IKlaraConnectorSettingsStore Store { get; set; }

    public IPayrollCompletenessGate Gate { get; } = Substitute.For<IPayrollCompletenessGate>();

    public IPayrollExportDataLoader Loader { get; } = Substitute.For<IPayrollExportDataLoader>();

    public IExportLogItemRepository ExportLogItems { get; } = Substitute.For<IExportLogItemRepository>();

    public IClientRepository Clients { get; } = Substitute.For<IClientRepository>();

    public PayrollCompletenessResult Completeness { get; set; } = new();

    public Dictionary<Guid, LatestExportedItem> CsvExports { get; set; } = [];

    public FakeLedger Ledger { get; }

    public FakeRuns Runs { get; }

    public FakeUnitOfWork UnitOfWork { get; }

    public MutableTimeProvider Clock { get; } = new(new DateTimeOffset(2027, 2, 3, 9, 0, 0, TimeSpan.Zero));

    public CapturingLoggerProvider Logs { get; } = new();

    public List<string> Events { get; } = [];

    public List<List<KlaraLedgerState>> CommittedStateAtPost { get; } = [];

    public KlaraPayrollPreviewService PreviewService() => new(
        Store, Gate, Loader, ExportLogItems, Ledger, Runs, Client(Server, Store, Logs), UnitOfWork, Clock,
        Logs.CreateLogger<KlaraPayrollPreviewService>());

    public KlaraPayrollSendService SendService() => new(
        Gate, Loader, Store, Runs, Ledger, Client(Server, Store, Logs), UnitOfWork, Clock,
        Logs.CreateLogger<KlaraPayrollSendService>());

    public KlaraConnectorAdministrationService AdministrationService() => new(
        Store, Ledger, Runs, Clients, Client(Server, Store, Logs), UnitOfWork, Clock);

    public Task<KlaraPreviewDto> PreviewJanuaryAsync() => PreviewService().PreviewAsync(January, JanuaryEnd, "admin-1");

    public Task<KlaraSendResultDto> SendAsync(KlaraPreviewDto preview) =>
        SendService().SendAsync(
            new KlaraSendRequest { RunId = preview.RunId!.Value, PlanHash = preview.PlanHash!, Confirmed = true },
            "admin-1");

    public void KlaraKnows(params object[] employees)
    {
        Server.OnEmployees = () => Json(System.Net.HttpStatusCode.OK, employees);
        Server.OnAddable = (id, _) => Json(System.Net.HttpStatusCode.OK, Addable(id, January, AllItems()));
    }

    public void Dispose() => Server.Dispose();

    private static T Copy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;

    public sealed class FakeLedger(KlaraConnectorHarness harness) : IKlaraSendLedgerRepository
    {
        public Dictionary<Guid, KlaraSendLedgerEntry> Committed { get; } = [];

        internal List<KlaraSendLedgerEntry> Staged { get; } = [];

        public Task AddAsync(KlaraSendLedgerEntry entry, CancellationToken cancellationToken = default)
        {
            harness.Events.Add("ledger-add:" + entry.State);
            Staged.Add(entry);
            return Task.CompletedTask;
        }

        public void Update(KlaraSendLedgerEntry entry)
        {
            harness.Events.Add("ledger-update:" + entry.State);
            Staged.Add(entry);
        }

        public Task<KlaraSendLedgerEntry?> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Committed.TryGetValue(id, out var entry) ? Copy(entry) : null);

        public Task<List<KlaraSendLedgerEntry>> GetBlockingAsync(
            IReadOnlyCollection<Guid> clientIds, DateOnly fromMonth, DateOnly untilMonth, CancellationToken cancellationToken = default) =>
            Task.FromResult(Committed.Values
                .Where(e => clientIds.Contains(e.ClientId) && e.Month >= fromMonth && e.Month <= untilMonth
                    && KlaraSendLedgerEntry.BlockingStates.Contains(e.State))
                .Select(Copy).ToList());

        public Task<List<KlaraSendLedgerEntry>> GetByRunAsync(Guid runId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Committed.Values.Where(e => e.RunId == runId).Select(Copy).ToList());

        public Task<List<KlaraSendLedgerEntry>> GetOpenAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Committed.Values
                .Where(e => e.State is KlaraLedgerState.Uncertain or KlaraLedgerState.Pending)
                .Select(Copy).ToList());

        public Task<bool> TryResolveAsync(
            Guid id,
            KlaraLedgerState expected,
            KlaraLedgerState target,
            string resolvedBy,
            DateTime resolvedAt,
            string note,
            CancellationToken cancellationToken = default)
        {
            if (!Committed.TryGetValue(id, out var entry) || entry.State != expected)
            {
                return Task.FromResult(false);
            }

            entry.State = target;
            entry.ResolvedBy = resolvedBy;
            entry.ResolvedAt = resolvedAt;
            entry.ResolutionNote = note;
            return Task.FromResult(true);
        }

        public void Seed(KlaraSendLedgerEntry entry) => Committed[entry.Id] = Copy(entry);
    }

    public sealed class FakeRuns(KlaraConnectorHarness harness) : IKlaraSendRunRepository
    {
        public Dictionary<Guid, KlaraSendRun> Committed { get; } = [];

        internal List<KlaraSendRun> Staged { get; } = [];

        public Task AddAsync(KlaraSendRun run, CancellationToken cancellationToken = default)
        {
            Staged.Add(run);
            return Task.CompletedTask;
        }

        public Task<KlaraSendRun?> GetAsync(Guid runId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Committed.TryGetValue(runId, out var run) ? Copy(run) : null);

        public Task<bool> TryClaimAsync(Guid runId, string sentBy, DateTime startedAt, CancellationToken cancellationToken = default)
        {
            if (!Committed.TryGetValue(runId, out var run) || run.State != KlaraSendRunState.Previewed)
            {
                return Task.FromResult(false);
            }

            run.State = KlaraSendRunState.Sending;
            harness.Events.Add("claim");
            return Task.FromResult(true);
        }

        public void Update(KlaraSendRun run) => Staged.Add(run);
    }

    public sealed class FakeUnitOfWork(KlaraConnectorHarness harness) : IUnitOfWork
    {
        public Func<int, Exception?>? FailCommit { get; set; }

        private int _commits;

        public Task CompleteAsync()
        {
            _commits++;
            harness.Events.Add("commit");
            if (FailCommit?.Invoke(_commits) is { } failure)
            {
                throw failure;
            }

            foreach (var entry in harness.Ledger.Staged)
            {
                var duplicate = KlaraSendLedgerEntry.BlockingStates.Contains(entry.State)
                    && harness.Ledger.Committed.Values.Any(c => c.Id != entry.Id
                        && c.ClientId == entry.ClientId && c.Month == entry.Month && c.KlaraCode == entry.KlaraCode
                        && KlaraSendLedgerEntry.BlockingStates.Contains(c.State));
                if (duplicate)
                {
                    throw new DatabaseUpdateException("duplicate key", null, isDuplicate: true);
                }
            }

            foreach (var entry in harness.Ledger.Staged)
            {
                harness.Ledger.Committed[entry.Id] = Copy(entry);
            }

            foreach (var run in harness.Runs.Staged)
            {
                harness.Runs.Committed[run.Id] = Copy(run);
            }

            harness.Ledger.Staged.Clear();
            harness.Runs.Staged.Clear();
            return Task.CompletedTask;
        }

        public void DiscardTrackedChanges()
        {
            harness.Ledger.Staged.Clear();
            harness.Runs.Staged.Clear();
        }

        public int Complete() => throw new NotSupportedException();

        public Task<ITransaction> BeginTransactionAsync() => throw new NotSupportedException();

        public Task CommitTransactionAsync(ITransaction transaction) => throw new NotSupportedException();

        public Task RollbackTransactionAsync(ITransaction transaction) => throw new NotSupportedException();

        public Task<TResult> ExecuteInTransactionAsync<TResult>(Func<Task<TResult>> operation) => throw new NotSupportedException();
    }
}
