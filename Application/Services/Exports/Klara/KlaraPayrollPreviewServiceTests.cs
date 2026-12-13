// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// KLARA dry run against the in-memory fake: only GET calls, whole months only, nothing called while the completeness
/// gate blocks or the connector is not configured, and every blocking reason of the design - no payslip (404), sealed
/// payslip or left employee (400), payslip of another month, code not addable, quantity not editable, person not found,
/// ambiguous or not active, already sent, uncertain earlier send, supplement - plus the notices (KLARA may create the
/// payslip on read, supplements go to the CSV list, CSV list already exported) and the stored run.
/// </summary>

using System.Net;
using Klacks.Api.Application.DTOs.Exports;
using Klacks.Api.Application.Exceptions;
using Klacks.Api.Domain.Exceptions;
using Klacks.Api.Domain.Models.Exports.Klara;
using static Klacks.UnitTest.Application.Services.Exports.Klara.KlaraTestKit;

namespace Klacks.UnitTest.Application.Services.Exports.Klara;

[TestFixture]
public class KlaraPayrollPreviewServiceTests
{
    private KlaraConnectorHarness _harness = null!;

    [SetUp]
    public void SetUp()
    {
        _harness = new KlaraConnectorHarness(
            Person(12, "Anna", Hours(new DateOnly(2027, 1, 4), 8m), Surcharge(new DateOnly(2027, 1, 4), 1m)));
        _harness.KlaraKnows(Employee(7, "12"), Employee(8, "112"));
    }

    [TearDown]
    public void TearDown()
    {
        _harness.Logs.Entries.ShouldAllBe(e => !e.Message.Contains(ApiKey));
        _harness.Dispose();
    }

    [Test]
    public async Task ACleanMonth_IsSendable_WithGetCallsOnly_AndStoresTheRun()
    {
        var preview = await _harness.PreviewJanuaryAsync();

        preview.CanSend.ShouldBeTrue();
        preview.SendableLineCount.ShouldBe(2);
        preview.PayslipMayBeCreatedByDryRun.ShouldBeTrue();
        preview.SupplementCsvFormat.ShouldBe("klara-ch");
        preview.Lines.ShouldAllBe(l => l.KlaraEmployeeId == 7 && l.KlaraContractId == 907 && l.KlaraPayslipId == 1007);
        _harness.Server.Requests.ShouldAllBe(r => r.Method == HttpMethod.Get);
        _harness.Server.Requests.Count(r => r.PathAndQuery.Contains("short-info")).ShouldBe(1);
        var run = _harness.Runs.Committed[preview.RunId!.Value];
        run.State.ShouldBe(KlaraSendRunState.Previewed);
        run.PlanHash.ShouldBe(preview.PlanHash);
        run.PlannedLineCount.ShouldBe(2);
    }

    [TestCase(2, 27)]
    [TestCase(1, 30)]
    public async Task PartialMonths_AreRefused(int fromDay, int untilDay)
    {
        await Should.ThrowAsync<InvalidRequestException>(() => _harness.PreviewService()
            .PreviewAsync(new DateOnly(2027, 1, fromDay), new DateOnly(2027, 1, untilDay), "admin-1"));
        _harness.Server.Requests.ShouldBeEmpty();
    }

    [Test]
    public async Task WithoutKey_NothingIsCalled()
    {
        _harness.Store = Store(apiKeySet: false);

        await Should.ThrowAsync<KlaraConnectorException>(() => _harness.PreviewJanuaryAsync());
        _harness.Server.Requests.ShouldBeEmpty();
    }

    [Test]
    public async Task AnIncompletePeriod_CallsNoKlaraAndStoresNoRun()
    {
        _harness.Completeness = new PayrollCompletenessResult
        {
            BlockerTotal = 1,
            Blockers = [new PayrollExportBlockerDto { Reason = PayrollExportBlockReason.DayNotLocked }],
        };

        var preview = await _harness.PreviewJanuaryAsync();

        preview.IsComplete.ShouldBeFalse();
        preview.CanSend.ShouldBeFalse();
        preview.RunId.ShouldBeNull();
        _harness.Server.Requests.ShouldBeEmpty();
    }

    [Test]
    public async Task NoPayslip_404_BlocksTheMonth()
    {
        _harness.Server.OnAddable = (_, _) => Error(HttpStatusCode.NotFound, "no payslip for 01.2027");

        var preview = await _harness.PreviewJanuaryAsync();

        AssertAllBlocked(preview, KlaraLineBlockReason.NoPayslip);
        preview.Lines[0].BlockDetail.ShouldContain("no payslip for 01.2027");
    }

    [TestCase("payslip is sealed")]
    [TestCase("employee has left")]
    public async Task SealedPayslipOrLeftEmployee_400_BlocksTheMonth(string message)
    {
        _harness.Server.OnAddable = (_, _) => Error(HttpStatusCode.BadRequest, message);

        var preview = await _harness.PreviewJanuaryAsync();

        AssertAllBlocked(preview, KlaraLineBlockReason.PayslipRejected);
        preview.Lines[0].BlockDetail.ShouldContain(message);
        preview.Lines[0].BlockDetail.ShouldContain("err-400");
    }

    [Test]
    public async Task APayslipOfAnotherMonth_IsBlocked()
    {
        _harness.Server.OnAddable = (id, _) => Json(HttpStatusCode.OK, Addable(id, new DateOnly(2027, 2, 1), AllItems()));

        AssertAllBlocked(await _harness.PreviewJanuaryAsync(), KlaraLineBlockReason.PayslipMonthMismatch);
    }

    [Test]
    public async Task UnknownCode_AndNotEditableQuantity_AreBlocked()
    {
        _harness.Server.OnAddable = (id, _) => Json(HttpStatusCode.OK, Addable(id, January, Item(BaseCode, "baseValue,value")));

        var preview = await _harness.PreviewJanuaryAsync();

        preview.Lines.Single(l => l.KlaraCode == BaseCode).BlockReason.ShouldBe(KlaraLineBlockReason.QuantityNotEditable);
        preview.Lines.Single(l => l.KlaraCode == SurchargeCode).BlockReason.ShouldBe(KlaraLineBlockReason.CodeNotAddable);
        preview.CanSend.ShouldBeFalse();
    }

    [Test]
    public async Task MissingAndAmbiguousEmployees_AreBlocked_NeverMatchedByName()
    {
        _harness.KlaraKnows(Employee(8, "112"), Employee(9, "120"));
        AssertAllBlocked(await _harness.PreviewJanuaryAsync(), KlaraLineBlockReason.EmployeeNotFound);

        _harness.KlaraKnows(Employee(7, "12"), Employee(9, "12"));
        AssertAllBlocked(await _harness.PreviewJanuaryAsync(), KlaraLineBlockReason.EmployeeAmbiguous);
        _harness.Server.Requests.ShouldNotContain(r => r.PathAndQuery.Contains("addable"));
    }

    [Test]
    public async Task AnInactiveEmployee_IsBlocked()
    {
        _harness.KlaraKnows(Employee(7, "12", status: "INACTIVE"));

        AssertAllBlocked(await _harness.PreviewJanuaryAsync(), KlaraLineBlockReason.EmployeeNotActive);
    }

    [TestCase(HttpStatusCode.Unauthorized)]
    [TestCase(HttpStatusCode.Forbidden)]
    [TestCase(HttpStatusCode.TooManyRequests)]
    [TestCase(HttpStatusCode.InternalServerError)]
    public async Task AKeyRefusalRateLimitOrOutage_StopsTheDryRun(HttpStatusCode status)
    {
        _harness.Server.OnEmployees = () => Error(status, "x");

        await Should.ThrowAsync<KlaraConnectorException>(() => _harness.PreviewJanuaryAsync());
        _harness.Runs.Committed.ShouldBeEmpty();
    }

    [Test]
    public async Task AnUncertainEarlierSend_Blocks()
    {
        SeedLedger(KlaraLedgerState.Uncertain, BaseCode, 8m);

        var preview = await _harness.PreviewJanuaryAsync();

        preview.Lines.Single(l => l.KlaraCode == BaseCode).BlockReason.ShouldBe(KlaraLineBlockReason.EarlierSendUncertain);
    }

    [Test]
    public async Task TheSameQuantitySentBefore_IsAlreadySent()
    {
        SeedLedger(KlaraLedgerState.Sent, BaseCode, 8m);
        SeedLedger(KlaraLedgerState.ResolvedSent, SurchargeCode, 1m);

        var preview = await _harness.PreviewJanuaryAsync();

        preview.Lines.ShouldAllBe(l => l.BlockReason == KlaraLineBlockReason.AlreadySent);
        preview.CanSend.ShouldBeFalse();
    }

    [Test]
    public async Task AChangedQuantityAfterASend_BlocksThePersonMonthAsSupplement()
    {
        SeedLedger(KlaraLedgerState.Sent, BaseCode, 8m);
        SeedLedger(KlaraLedgerState.ResolvedSent, SurchargeCode, 0.5m);

        var preview = await _harness.PreviewJanuaryAsync();

        preview.Lines.ShouldAllBe(l => l.BlockReason == KlaraLineBlockReason.SupplementNotSent);
        preview.Lines[0].BlockDetail.ShouldContain("klara-ch");
        preview.CanSend.ShouldBeFalse();
    }

    [Test]
    public async Task ARemappedCodeAfterASend_IsASupplement_NotASecondBooking()
    {
        SeedLedger(KlaraLedgerState.Sent, "1004", 8m);

        var preview = await _harness.PreviewJanuaryAsync();

        preview.Lines.ShouldAllBe(l => l.BlockReason == KlaraLineBlockReason.SupplementNotSent);
    }

    [Test]
    public async Task ANewAbsenceCodeNextToAChangedCode_IsNotSentEither()
    {
        _harness.Employees[0].Entries.Add(AbsenceDays(new DateOnly(2027, 1, 6), 1m));
        SeedLedger(KlaraLedgerState.Sent, BaseCode, 7m);

        var preview = await _harness.PreviewJanuaryAsync();

        preview.Lines.Count.ShouldBe(3);
        preview.Lines.ShouldAllBe(l => l.BlockReason == KlaraLineBlockReason.SupplementNotSent);
    }

    [Test]
    public async Task ACodeNotYetSentForTheMonth_StaysSendable_NextToASentCode()
    {
        SeedLedger(KlaraLedgerState.Sent, BaseCode, 8m);

        var preview = await _harness.PreviewJanuaryAsync();

        preview.Lines.Single(l => l.KlaraCode == BaseCode).BlockReason.ShouldBe(KlaraLineBlockReason.AlreadySent);
        preview.Lines.Single(l => l.KlaraCode == SurchargeCode).BlockReason.ShouldBe(KlaraLineBlockReason.None);
        preview.SendableLineCount.ShouldBe(1);
    }

    [Test]
    public async Task ARejectedOrResolvedNotSentRow_DoesNotBlock()
    {
        SeedLedger(KlaraLedgerState.Rejected, BaseCode, 8m);
        SeedLedger(KlaraLedgerState.ResolvedNotSent, SurchargeCode, 1m);

        (await _harness.PreviewJanuaryAsync()).SendableLineCount.ShouldBe(2);
    }

    [Test]
    public async Task AnExportedCsvList_IsFlaggedAsDoubleBookingRisk()
    {
        var anna = _harness.Employees[0].ClientId;
        _harness.CsvExports = new Dictionary<Guid, LatestExportedItem> { [anna] = new(anna, "h", 1) };

        var preview = await _harness.PreviewJanuaryAsync();

        preview.Lines.ShouldAllBe(l => l.CsvListAlreadyExported);
    }

    private void SeedLedger(KlaraLedgerState state, string code, decimal quantity)
    {
        var anna = _harness.Employees[0].ClientId;
        _harness.Ledger.Seed(new KlaraSendLedgerEntry
        {
            Id = Guid.NewGuid(),
            ClientId = anna,
            Month = January,
            KlaraCode = code,
            Unit = PayrollQuantityUnit.Hours,
            Quantity = quantity,
            State = state,
            ContentHash = Klacks.Api.Application.Services.Exports.Klara.KlaraLineBuilder.ComputeContentHash(
                anna, January, code, PayrollQuantityUnit.Hours, quantity),
        });
    }

    private static void AssertAllBlocked(Klacks.Api.Application.DTOs.Exports.Klara.KlaraPreviewDto preview, KlaraLineBlockReason reason)
    {
        preview.Lines.ShouldNotBeEmpty();
        preview.Lines.ShouldAllBe(l => l.BlockReason == reason);
        preview.CanSend.ShouldBeFalse();
        preview.RunId.ShouldBeNull();
    }
}
