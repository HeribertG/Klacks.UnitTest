// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// KLARA send against the in-memory fake: the ledger row is committed as Pending before each POST and updated after it;
/// each POST leaves once; a timeout makes the line Uncertain, stops the run and blocks a new send of the line until it
/// is cleared; 401/403/429 stop the run; a partial success stays partial; a run is sent at most once, only with explicit
/// confirmation, matching plan hash, a fresh preview and unchanged figures; a duplicate ledger row skips the POST; a
/// client disconnect does not cut a POST; the key appears in no log line and no result.
/// </summary>

using System.Net;
using System.Text.Json;
using Klacks.Api.Application.DTOs.Exports;
using Klacks.Api.Application.DTOs.Exports.Klara;
using Klacks.Api.Application.Exceptions;
using Klacks.Api.Domain.Exceptions;
using Klacks.Api.Domain.Models.Exports.Payroll;
using static Klacks.UnitTest.Application.Services.Exports.Klara.KlaraTestKit;

namespace Klacks.UnitTest.Application.Services.Exports.Klara;

[TestFixture]
public class KlaraPayrollSendServiceTests
{
    private KlaraConnectorHarness _harness = null!;

    [SetUp]
    public void SetUp()
    {
        _harness = new KlaraConnectorHarness(
            Person(12, "Anna", Hours(new DateOnly(2027, 1, 4), 8m), Surcharge(new DateOnly(2027, 1, 4), 1m)),
            Person(13, "Ben", Hours(new DateOnly(2027, 1, 5), 6m)));
        _harness.KlaraKnows(Employee(7, "12"), Employee(8, "13"));
        var nextId = 100;
        _harness.Server.OnPost = _ => Json(HttpStatusCode.OK, new { id = nextId++, code = BaseCode });
    }

    [TearDown]
    public void TearDown()
    {
        _harness.Logs.Entries.ShouldAllBe(e => !e.Message.Contains(ApiKey));
        _harness.Dispose();
    }

    [Test]
    public async Task EveryLine_IsCommittedPendingBeforeItsPost_AndSentOnce()
    {
        var preview = await _harness.PreviewJanuaryAsync();
        _harness.Events.Clear();

        var result = await _harness.SendAsync(preview);

        result.State.ShouldBe(KlaraSendRunState.Completed);
        result.SentCount.ShouldBe(3);
        _harness.Server.PostCount.ShouldBe(3);
        var sequence = string.Join(" ", _harness.Events.Where(e => e != "claim"));
        sequence.ShouldBe(string.Join(" ", Enumerable.Repeat("ledger-add:Pending commit post ledger-update:Sent commit", 3)) + " commit");
        _harness.CommittedStateAtPost.ShouldAllBe(states => states.Last() == KlaraLedgerState.Pending);
        _harness.Ledger.Committed.Values.ShouldAllBe(e => e.State == KlaraLedgerState.Sent && e.KlaraItemId >= 100);
        _harness.Ledger.Committed.Values.ShouldAllBe(e => e.Remark.StartsWith("Klacks 2027-01-01..2027-01-31 "));
        _harness.Runs.Committed[preview.RunId!.Value].State.ShouldBe(KlaraSendRunState.Completed);
        JsonSerializer.Serialize(result).ShouldNotContain(ApiKey);
    }

    [Test]
    public async Task ATimeout_LeavesTheLineUncertain_StopsTheRun_AndBlocksANewSend()
    {
        var preview = await _harness.PreviewJanuaryAsync();
        var posts = 0;
        _harness.Server.OnPost = _ => ++posts == 2
            ? throw new TaskCanceledException("timeout")
            : Json(HttpStatusCode.OK, new { id = 500 + posts, code = BaseCode });

        var result = await _harness.SendAsync(preview);

        result.State.ShouldBe(KlaraSendRunState.Partial);
        result.SentCount.ShouldBe(1);
        result.UncertainCount.ShouldBe(1);
        result.NotAttemptedCount.ShouldBe(1);
        result.AbortReason.ShouldNotBeNull();
        _harness.Server.PostCount.ShouldBe(2);
        var uncertain = _harness.Ledger.Committed.Values.Single(e => e.State == KlaraLedgerState.Uncertain);
        uncertain.HttpStatus.ShouldBeNull();

        await Should.ThrowAsync<KlaraConnectorException>(() => _harness.SendAsync(preview));

        var again = await _harness.PreviewJanuaryAsync();
        again.Lines.Single(l => l.ClientId == uncertain.ClientId && l.KlaraCode == uncertain.KlaraCode)
            .BlockReason.ShouldBe(KlaraLineBlockReason.EarlierSendUncertain);
        _harness.Server.PostCount.ShouldBe(2);
    }

    [Test]
    public async Task AServerError_IsUncertain()
    {
        var preview = await _harness.PreviewJanuaryAsync();
        _harness.Server.OnPost = _ => Error(HttpStatusCode.InternalServerError, "boom");

        var result = await _harness.SendAsync(preview);

        result.State.ShouldBe(KlaraSendRunState.Aborted);
        result.UncertainCount.ShouldBe(1);
        result.NotAttemptedCount.ShouldBe(2);
        _harness.Server.PostCount.ShouldBe(1);
    }

    [TestCase(HttpStatusCode.Unauthorized)]
    [TestCase(HttpStatusCode.Forbidden)]
    [TestCase(HttpStatusCode.TooManyRequests)]
    public async Task KeyRefusalOrRateLimit_RejectsTheLineAndStopsTheRun(HttpStatusCode status)
    {
        var preview = await _harness.PreviewJanuaryAsync();
        _harness.Server.OnPost = _ => Error(status, "stop");

        var result = await _harness.SendAsync(preview);

        result.RejectedCount.ShouldBe(1);
        result.NotAttemptedCount.ShouldBe(2);
        _harness.Server.PostCount.ShouldBe(1);
        _harness.Ledger.Committed.Values.Single().State.ShouldBe(KlaraLedgerState.Rejected);
    }

    [Test]
    public async Task ARejectedLine_DoesNotStopTheRun()
    {
        var preview = await _harness.PreviewJanuaryAsync();
        var posts = 0;
        _harness.Server.OnPost = _ => ++posts == 1
            ? Error(HttpStatusCode.BadRequest, "payslip sealed")
            : Json(HttpStatusCode.OK, new { id = 700 + posts, code = BaseCode });

        var result = await _harness.SendAsync(preview);

        result.State.ShouldBe(KlaraSendRunState.Partial);
        result.SentCount.ShouldBe(2);
        result.RejectedCount.ShouldBe(1);
        result.Lines.Single(l => l.Outcome == KlaraSendLineOutcome.Rejected).Message.ShouldBe("payslip sealed");
    }

    [Test]
    public async Task APayslipSealedSinceTheDryRun_IsSkippedWithoutPost()
    {
        var preview = await _harness.PreviewJanuaryAsync();
        _harness.Server.OnAddable = (_, _) => Error(HttpStatusCode.BadRequest, "sealed");

        var result = await _harness.SendAsync(preview);

        _harness.Server.PostCount.ShouldBe(0);
        result.Lines.ShouldAllBe(l => l.Outcome == KlaraSendLineOutcome.SkippedBeforeSend);
        _harness.Ledger.Committed.ShouldBeEmpty();
        result.State.ShouldBe(KlaraSendRunState.Aborted);
    }

    [Test]
    public async Task ADuplicateLedgerRow_SkipsThePost()
    {
        var preview = await _harness.PreviewJanuaryAsync();
        var anna = _harness.Employees[0].ClientId;
        _harness.Ledger.Seed(new Klacks.Api.Domain.Models.Exports.Klara.KlaraSendLedgerEntry
        {
            Id = Guid.NewGuid(),
            ClientId = anna,
            Month = January,
            KlaraCode = BaseCode,
            State = KlaraLedgerState.Sent,
        });

        var result = await _harness.SendAsync(preview);

        result.Lines.Single(l => l.ClientId == anna && l.KlaraCode == BaseCode).Outcome.ShouldBe(KlaraSendLineOutcome.AlreadyInLedger);
        _harness.Server.PostCount.ShouldBe(2);
        result.SentCount.ShouldBe(2);
    }

    [Test]
    public async Task ALedgerThatCannotBeWritten_SendsNothing()
    {
        var preview = await _harness.PreviewJanuaryAsync();
        _harness.UnitOfWork.FailCommit = _ => new InvalidOperationException("database down");

        await Should.ThrowAsync<InvalidOperationException>(() => _harness.SendAsync(preview));

        _harness.Server.PostCount.ShouldBe(0);
    }

    [Test]
    public async Task AFailedOutcomeCommit_StopsTheRun_AndTheRowStaysPending()
    {
        var preview = await _harness.PreviewJanuaryAsync();
        var commits = 0;
        _harness.UnitOfWork.FailCommit = _ => ++commits == 2 ? new InvalidOperationException("database down") : null;

        var result = await _harness.SendAsync(preview);

        _harness.Server.PostCount.ShouldBe(1);
        _harness.Ledger.Committed.Values.Single().State.ShouldBe(KlaraLedgerState.Pending);
        result.UncertainCount.ShouldBe(1);
        result.NotAttemptedCount.ShouldBe(2);
    }

    [Test]
    public async Task AnUnexpectedErrorAfterTheClaim_ClosesTheRunAsStopped()
    {
        var preview = await _harness.PreviewJanuaryAsync();
        _harness.Loader.LoadAsync(Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<IReadOnlyCollection<Guid>?>(), Arg.Any<CancellationToken>())
            .Returns<Task<PayrollExportData>>(_ => throw new InvalidOperationException("loader down"));

        await Should.ThrowAsync<InvalidOperationException>(() => _harness.SendAsync(preview));

        _harness.Server.PostCount.ShouldBe(0);
        var run = _harness.Runs.Committed[preview.RunId!.Value];
        run.State.ShouldBe(KlaraSendRunState.Aborted);
        run.NotAttemptedCount.ShouldBe(3);
    }

    [Test]
    public async Task WithoutConfirmation_NothingIsSent()
    {
        var preview = await _harness.PreviewJanuaryAsync();

        await Should.ThrowAsync<InvalidRequestException>(() => _harness.SendService().SendAsync(
            new KlaraSendRequest { RunId = preview.RunId!.Value, PlanHash = preview.PlanHash!, Confirmed = false }, "admin-1"));
        _harness.Server.PostCount.ShouldBe(0);
    }

    [Test]
    public async Task AWrongPlanHash_OrAnOldPreview_SendsNothing()
    {
        var preview = await _harness.PreviewJanuaryAsync();

        await Should.ThrowAsync<KlaraConnectorException>(() => _harness.SendService().SendAsync(
            new KlaraSendRequest { RunId = preview.RunId!.Value, PlanHash = "other", Confirmed = true }, "admin-1"));

        _harness.Clock.Now = _harness.Clock.Now.AddMinutes(31);
        await Should.ThrowAsync<KlaraConnectorException>(() => _harness.SendAsync(preview));
        _harness.Server.PostCount.ShouldBe(0);
    }

    [Test]
    public async Task ChangedFiguresSinceTheDryRun_SendNothing()
    {
        var preview = await _harness.PreviewJanuaryAsync();
        _harness.Employees[1].Entries.Add(Hours(new DateOnly(2027, 1, 6), 2m));

        await Should.ThrowAsync<KlaraConnectorException>(() => _harness.SendAsync(preview));

        _harness.Server.PostCount.ShouldBe(0);
        _harness.Runs.Committed[preview.RunId!.Value].State.ShouldBe(KlaraSendRunState.Aborted);
    }

    [Test]
    public async Task AReopenedPeriod_SendsNothing()
    {
        var preview = await _harness.PreviewJanuaryAsync();
        _harness.Completeness = new PayrollCompletenessResult { BlockerTotal = 1 };

        await Should.ThrowAsync<KlaraConnectorException>(() => _harness.SendAsync(preview));
        _harness.Server.PostCount.ShouldBe(0);
    }

    [Test]
    public async Task ARun_IsSentAtMostOnce()
    {
        var preview = await _harness.PreviewJanuaryAsync();
        await _harness.SendAsync(preview);

        await Should.ThrowAsync<KlaraConnectorException>(() => _harness.SendAsync(preview));

        _harness.Server.PostCount.ShouldBe(3);
    }

    [Test]
    public async Task ACancelledRequest_DoesNotCutAPost_AndStopsBeforeTheNextPerson()
    {
        var preview = await _harness.PreviewJanuaryAsync();
        using var cts = new CancellationTokenSource();
        _harness.Server.BeforePost = _ => cts.Cancel();

        var result = await _harness.SendService().SendAsync(
            new KlaraSendRequest { RunId = preview.RunId!.Value, PlanHash = preview.PlanHash!, Confirmed = true },
            "admin-1",
            cts.Token);

        result.SentCount.ShouldBeGreaterThan(0);
        _harness.Ledger.Committed.Values.ShouldAllBe(e => e.State == KlaraLedgerState.Sent);
        result.NotAttemptedCount.ShouldBeGreaterThan(0);
    }

    [Test]
    public async Task AfterAnUncertainLineIsClearedAsNotFound_OnlyThatLineIsSentAgain()
    {
        var preview = await _harness.PreviewJanuaryAsync();
        var posts = 0;
        _harness.Server.OnPost = _ => ++posts == 2
            ? throw new TaskCanceledException("timeout")
            : Json(HttpStatusCode.OK, new { id = 800 + posts, code = BaseCode });
        await _harness.SendAsync(preview);
        var uncertain = _harness.Ledger.Committed.Values.Single(e => e.State == KlaraLedgerState.Uncertain);

        _harness.Clock.Now = _harness.Clock.Now.AddMinutes(1);
        await _harness.AdministrationService().ResolveLedgerEntryAsync(
            uncertain.Id, new KlaraResolveLedgerRequest { FoundInKlara = false, Note = "not on payslip 1007" }, "admin-1");
        var again = await _harness.PreviewJanuaryAsync();

        again.Lines.Single(l => l.ClientId == uncertain.ClientId && l.KlaraCode == uncertain.KlaraCode)
            .BlockReason.ShouldBe(KlaraLineBlockReason.None);
        again.SendableLineCount.ShouldBe(2);

        var postsBefore = _harness.Server.PostCount;
        var result = await _harness.SendAsync(again);

        result.State.ShouldBe(KlaraSendRunState.Completed);
        result.SentCount.ShouldBe(2);
        (_harness.Server.PostCount - postsBefore).ShouldBe(2);
        _harness.Ledger.Committed.Values.Count(e => e.State == KlaraLedgerState.Sent).ShouldBe(3);
    }

    [Test]
    public async Task AfterARejectedLine_OnlyThatLineIsSentAgain()
    {
        var preview = await _harness.PreviewJanuaryAsync();
        var posts = 0;
        _harness.Server.OnPost = _ => ++posts == 2
            ? Error(HttpStatusCode.BadRequest, "code not on contract")
            : Json(HttpStatusCode.OK, new { id = 900 + posts, code = BaseCode });
        await _harness.SendAsync(preview);

        var again = await _harness.PreviewJanuaryAsync();

        again.SendableLineCount.ShouldBe(1);
        again.Lines.Count(l => l.BlockReason == KlaraLineBlockReason.AlreadySent).ShouldBe(2);
    }
}
