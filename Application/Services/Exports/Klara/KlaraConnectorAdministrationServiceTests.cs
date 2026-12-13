// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// KLARA administration: the settings DTO never carries the key (only whether one is set) and shows the fixed base
/// address; a key with spaces or control characters is refused; a code with two units is refused; clearing a ledger row
/// needs a note, works only on uncertain rows or on pending rows older than the stale limit, and frees the line for a
/// new send only when the item was not found in KLARA. The open rows carry the person's name, and a run is read back
/// per line from its ledger rows (Sent, Uncertain, a Pending row as Uncertain, lines without a row as NotAttempted).
/// </summary>

using System.Text.Json;
using Klacks.Api.Application.Constants;
using Klacks.Api.Application.DTOs.Exports.Klara;
using Klacks.Api.Application.Exceptions;
using Klacks.Api.Domain.Exceptions;
using Klacks.Api.Domain.Models.Exports.Klara;
using static Klacks.UnitTest.Application.Services.Exports.Klara.KlaraTestKit;

namespace Klacks.UnitTest.Application.Services.Exports.Klara;

[TestFixture]
public class KlaraConnectorAdministrationServiceTests
{
    private KlaraConnectorHarness _harness = null!;

    [SetUp]
    public void SetUp() => _harness = new KlaraConnectorHarness(Person(12, "Anna", Hours(January, 8m)));

    [TearDown]
    public void TearDown() => _harness.Dispose();

    [Test]
    public async Task Settings_NeverCarryTheKey()
    {
        var settings = await _harness.AdministrationService().GetSettingsAsync();

        settings.ApiKeySet.ShouldBeTrue();
        settings.BaseUrl.ShouldBe(KlaraConnectorConstants.BaseUrl);
        JsonSerializer.Serialize(settings).ShouldNotContain(ApiKey);
    }

    [TestCase("key with space")]
    [TestCase("key\nnewline")]
    [TestCase("schlüssel")]
    public async Task AnInvalidKey_IsRefused_AndNothingIsStored(string key)
    {
        await Should.ThrowAsync<InvalidRequestException>(() => _harness.AdministrationService().SaveSettingsAsync(
            new KlaraConnectorSettingsUpdateRequest { ApiKey = key, Mapping = Mapping() }));

        await _harness.Store.DidNotReceive().StageApiKeyAsync(Arg.Any<string>());
    }

    [Test]
    public async Task OneCodeWithTwoUnits_IsRefused()
    {
        var mapping = Mapping();
        mapping.SurchargeHours = new KlaraWageTypeTargetDto { Code = AbsenceCode, Unit = PayrollQuantityUnit.Hours };

        await Should.ThrowAsync<InvalidRequestException>(() => _harness.AdministrationService().SaveSettingsAsync(
            new KlaraConnectorSettingsUpdateRequest { Mapping = mapping }));
    }

    [Test]
    public async Task TestConnection_WithoutKey_CallsNothing()
    {
        _harness.Store = Store(apiKeySet: false);

        await Should.ThrowAsync<KlaraConnectorException>(() => _harness.AdministrationService().TestConnectionAsync());
        _harness.Server.Requests.ShouldBeEmpty();
    }

    [TestCase("")]
    [TestCase("   ")]
    public async Task Resolve_NeedsANote(string note)
    {
        var entry = Seed(KlaraLedgerState.Uncertain, minutesAgo: 1);

        await Should.ThrowAsync<InvalidRequestException>(() => _harness.AdministrationService()
            .ResolveLedgerEntryAsync(entry.Id, new KlaraResolveLedgerRequest { FoundInKlara = true, Note = note }, "admin-1"));
    }

    [TestCase(KlaraLedgerState.Sent, 60)]
    [TestCase(KlaraLedgerState.Rejected, 60)]
    [TestCase(KlaraLedgerState.ResolvedSent, 60)]
    [TestCase(KlaraLedgerState.Pending, 5)]
    public async Task Resolve_RefusesRowsThatAreNotOpen(KlaraLedgerState state, int minutesAgo)
    {
        var entry = Seed(state, minutesAgo);

        await Should.ThrowAsync<KlaraConnectorException>(() => _harness.AdministrationService()
            .ResolveLedgerEntryAsync(entry.Id, new KlaraResolveLedgerRequest { FoundInKlara = false, Note = "checked" }, "admin-1"));
    }

    [TestCase(true, KlaraLedgerState.ResolvedSent)]
    [TestCase(false, KlaraLedgerState.ResolvedNotSent)]
    public async Task Resolve_RecordsTheFinding(bool found, KlaraLedgerState expected)
    {
        var entry = Seed(KlaraLedgerState.Uncertain, minutesAgo: 1);

        var result = await _harness.AdministrationService().ResolveLedgerEntryAsync(
            entry.Id, new KlaraResolveLedgerRequest { FoundInKlara = found, Note = "checked payslip 1007" }, "admin-2");

        result.State.ShouldBe(expected);
        var stored = _harness.Ledger.Committed[entry.Id];
        stored.ResolvedBy.ShouldBe("admin-2");
        stored.ResolutionNote.ShouldBe("checked payslip 1007");
    }

    [Test]
    public async Task ASecondResolve_OfTheSameRow_IsRefused()
    {
        var entry = Seed(KlaraLedgerState.Uncertain, minutesAgo: 1);
        var first = _harness.AdministrationService();
        var second = _harness.AdministrationService();

        await first.ResolveLedgerEntryAsync(
            entry.Id, new KlaraResolveLedgerRequest { FoundInKlara = true, Note = "found" }, "admin-1");
        await Should.ThrowAsync<KlaraConnectorException>(() => second.ResolveLedgerEntryAsync(
            entry.Id, new KlaraResolveLedgerRequest { FoundInKlara = false, Note = "not found" }, "admin-2"));

        _harness.Ledger.Committed[entry.Id].State.ShouldBe(KlaraLedgerState.ResolvedSent);
    }

    [Test]
    public async Task AStalePendingRow_CanBeResolved()
    {
        var entry = Seed(KlaraLedgerState.Pending, minutesAgo: 11);

        (await _harness.AdministrationService().ListOpenLedgerEntriesAsync()).Single().IsResolvable.ShouldBeTrue();
        var result = await _harness.AdministrationService().ResolveLedgerEntryAsync(
            entry.Id, new KlaraResolveLedgerRequest { FoundInKlara = false, Note = "not in KLARA" }, "admin-1");

        result.State.ShouldBe(KlaraLedgerState.ResolvedNotSent);
    }

    [Test]
    public async Task OpenRows_CarryThePersonsName()
    {
        var entry = Seed(KlaraLedgerState.Uncertain, minutesAgo: 1);
        _harness.Clients.GetDisplayNamesAsync(
                Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.SequenceEqual(new[] { entry.ClientId })), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, string> { [entry.ClientId] = "Anna Muster" });

        var open = await _harness.AdministrationService().ListOpenLedgerEntriesAsync();

        open.Single().ClientName.ShouldBe("Anna Muster");
    }

    [Test]
    public async Task ARunStoppedByATimeout_IsReadBackPerLine()
    {
        _harness.Dispose();
        _harness = new KlaraConnectorHarness(
            Person(12, "Anna", Hours(January, 8m), Surcharge(January, 1m)),
            Person(13, "Ben", Hours(January.AddDays(1), 6m)));
        _harness.KlaraKnows(Employee(7, "12"), Employee(8, "13"));
        var preview = await _harness.PreviewJanuaryAsync();
        var posts = 0;
        _harness.Server.OnPost = _ => ++posts == 2
            ? throw new TaskCanceledException("timeout")
            : Json(System.Net.HttpStatusCode.OK, new { id = 500 + posts, code = BaseCode });
        var sent = await _harness.SendAsync(preview);

        var run = await _harness.AdministrationService().GetRunAsync(preview.RunId!.Value);

        run.RunId.ShouldBe(preview.RunId!.Value);
        run.State.ShouldBe(KlaraSendRunState.Partial);
        run.FromDate.ShouldBe(January);
        run.SentCount.ShouldBe(1);
        run.UncertainCount.ShouldBe(1);
        run.NotAttemptedCount.ShouldBe(1);
        run.AbortReason.ShouldBeNull();
        run.Lines.Select(l => (l.ClientId, l.KlaraCode, l.Outcome))
            .ShouldBe(sent.Lines.Select(l => (l.ClientId, l.KlaraCode, l.Outcome)));
        var uncertain = run.Lines.Single(l => l.Outcome == KlaraSendLineOutcome.Uncertain);
        uncertain.LedgerState.ShouldBe(KlaraLedgerState.Uncertain);
        uncertain.Remark.ShouldNotBeNullOrEmpty();
        run.Lines.Single(l => l.Outcome == KlaraSendLineOutcome.NotAttempted).LedgerEntryId.ShouldBeNull();
    }

    [Test]
    public async Task APendingRowOfARun_ReadsAsUncertain()
    {
        KlaraKnowsAnna();
        var preview = await _harness.PreviewJanuaryAsync();
        var commits = 0;
        _harness.UnitOfWork.FailCommit = _ => ++commits == 2 ? new InvalidOperationException("database down") : null;
        await _harness.SendAsync(preview);
        _harness.UnitOfWork.FailCommit = null;

        var run = await _harness.AdministrationService().GetRunAsync(preview.RunId!.Value);

        var line = run.Lines.Single(l => l.LedgerEntryId != null);
        line.LedgerState.ShouldBe(KlaraLedgerState.Pending);
        line.Outcome.ShouldBe(KlaraSendLineOutcome.Uncertain);
    }

    [Test]
    public async Task AResolvedRow_ReadsAsWhatTheAdministratorFound()
    {
        KlaraKnowsAnna();
        var preview = await _harness.PreviewJanuaryAsync();
        _harness.Server.OnPost = _ => Error(System.Net.HttpStatusCode.InternalServerError, "boom");
        await _harness.SendAsync(preview);
        var entry = _harness.Ledger.Committed.Values.Single();
        await _harness.AdministrationService().ResolveLedgerEntryAsync(
            entry.Id, new KlaraResolveLedgerRequest { FoundInKlara = true, Note = "found" }, "admin-1");

        var run = await _harness.AdministrationService().GetRunAsync(preview.RunId!.Value);

        var line = run.Lines.Single(l => l.LedgerEntryId == entry.Id);
        line.LedgerState.ShouldBe(KlaraLedgerState.ResolvedSent);
        line.Outcome.ShouldBe(KlaraSendLineOutcome.Sent);
    }

    [Test]
    public async Task AnUnknownRun_IsNotFound()
    {
        await Should.ThrowAsync<KeyNotFoundException>(() => _harness.AdministrationService().GetRunAsync(Guid.NewGuid()));
    }

    private void KlaraKnowsAnna()
    {
        _harness.KlaraKnows(Employee(7, "12"));
        _harness.Server.OnPost = _ => Json(System.Net.HttpStatusCode.OK, new { id = 100, code = BaseCode });
    }

    private KlaraSendLedgerEntry Seed(KlaraLedgerState state, int minutesAgo)
    {
        var entry = new KlaraSendLedgerEntry
        {
            Id = Guid.NewGuid(),
            ClientId = _harness.Employees[0].ClientId,
            Month = January,
            KlaraCode = BaseCode,
            Unit = PayrollQuantityUnit.Hours,
            Quantity = 8m,
            State = state,
            AttemptedAt = _harness.Clock.Now.UtcDateTime.AddMinutes(-minutesAgo),
        };
        _harness.Ledger.Seed(entry);
        return entry;
    }
}
