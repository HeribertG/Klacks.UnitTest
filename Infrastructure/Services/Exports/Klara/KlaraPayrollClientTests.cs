// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Pins the KLARA HTTP adapter against an in-memory fake (no network): the fixed host, the X-API-KEY header and no key
/// in the URL, the month format, a body with only code, quantity and remark, and the outcome classification - 2xx with a
/// readable body Ok; 400, 401, 403, 404, 429 Rejected with KLARA's uuid and message; timeout, connection failure, 5xx,
/// redirect, other 4xx, truncated JSON and a 200 without item id Uncertain. Every call is made exactly once. The key
/// never appears in a log line or in a result.
/// </summary>

using System.Net;
using System.Text.Json;
using Klacks.Api.Application.Constants;
using Klacks.UnitTest.Application.Services.Exports.Klara;
using static Klacks.UnitTest.Application.Services.Exports.Klara.KlaraTestKit;

namespace Klacks.UnitTest.Infrastructure.Services.Exports.Klara;

[TestFixture]
public class KlaraPayrollClientTests
{
    private FakeKlaraServer _server = null!;
    private CapturingLoggerProvider _logs = null!;

    [SetUp]
    public void SetUp()
    {
        _server = new FakeKlaraServer();
        _logs = new CapturingLoggerProvider();
    }

    [TearDown]
    public void TearDown()
    {
        _server.Dispose();
        var entries = _logs.Entries;
        _logs.Dispose();
        foreach (var entry in entries)
        {
            entry.Message.ShouldNotContain(ApiKey);
            (entry.Exception?.ToString() ?? string.Empty).ShouldNotContain(ApiKey);
        }
    }

    [Test]
    public async Task ListEmployees_SendsTheKeyOnlyInTheHeader_ToTheFixedHost()
    {
        _server.OnEmployees = () => Json(HttpStatusCode.OK, new[] { Employee(7, "12") });

        var result = await Client(_server, Store(), _logs).ListEmployeesAsync(CancellationToken.None);

        result.IsOk.ShouldBeTrue();
        result.Value!.Single().EmployeeNumber.ShouldBe("12");
        var request = _server.Requests.Single();
        request.Host.ShouldBe("api.klara.ch");
        request.PathAndQuery.ShouldBe("/core/v1/employees/short-info?status=ALL");
        request.ApiKeyHeader.ShouldBe(ApiKey);
        request.PathAndQuery.ShouldNotContain(ApiKey);
    }

    [Test]
    public async Task WithoutAKey_NoRequestIsSent()
    {
        var result = await Client(_server, Store(apiKeySet: false), _logs).ListEmployeesAsync(CancellationToken.None);

        result.Outcome.ShouldBe(KlaraCallOutcome.Rejected);
        _server.Requests.ShouldBeEmpty();
    }

    [Test]
    public async Task Addable_UsesTheMonthFormat_AndParsesThePayslip()
    {
        _server.OnAddable = (id, month) => Json(HttpStatusCode.OK, Addable(id, January, AllItems()));

        var result = await Client(_server, Store(), _logs).GetAddableSalaryItemsAsync(7, January, CancellationToken.None);

        result.IsOk.ShouldBeTrue();
        result.Value!.ContractId.ShouldBe(907);
        result.Value.PayslipId.ShouldBe(1007);
        result.Value.SalaryItems!.Count.ShouldBe(3);
        _server.Requests.Single().PathAndQuery.ShouldBe("/core/v1/payroll/employees/7/addable-salary-items?month=01.2027");
    }

    [TestCase(HttpStatusCode.NotFound)]
    [TestCase(HttpStatusCode.BadRequest)]
    public async Task Addable_ClientErrors_AreRejectedWithKlarasMessage(HttpStatusCode status)
    {
        _server.OnAddable = (_, _) => Error(status, "payslip sealed");

        var result = await Client(_server, Store(), _logs).GetAddableSalaryItemsAsync(7, January, CancellationToken.None);

        result.Outcome.ShouldBe(KlaraCallOutcome.Rejected);
        result.HttpStatus.ShouldBe((int)status);
        result.ErrorMessage.ShouldBe("payslip sealed");
        result.ErrorUuid.ShouldBe("err-" + (int)status);
    }

    [Test]
    public async Task Addable_WithoutContractOrPayslip_IsUncertain()
    {
        _server.OnAddable = (_, _) => Json(HttpStatusCode.OK, new { employeeId = 7, salaryItems = Array.Empty<object>() });

        var result = await Client(_server, Store(), _logs).GetAddableSalaryItemsAsync(7, January, CancellationToken.None);

        result.Outcome.ShouldBe(KlaraCallOutcome.Uncertain);
    }

    [Test]
    public async Task AddSalaryItem_SendsOnlyCodeQuantityAndRemark_Once()
    {
        _server.OnPost = _ => Json(HttpStatusCode.OK, new { id = 55, code = BaseCode });

        var result = await Client(_server, Store(), _logs)
            .AddSalaryItemAsync(907, 1007, BaseCode, 16.25m, "Klacks remark", CancellationToken.None);

        result.IsOk.ShouldBeTrue();
        result.Value!.Id.ShouldBe(55);
        var request = _server.Requests.Single();
        request.PathAndQuery.ShouldBe("/core/v1/payroll/contracts/907/payslips/1007/salary-items");
        using var body = JsonDocument.Parse(request.Body!);
        body.RootElement.EnumerateObject().Select(p => p.Name).ShouldBe(["code", "salaryItemValues", "remark"]);
        body.RootElement.GetProperty("code").GetString().ShouldBe(BaseCode);
        body.RootElement.GetProperty("remark").GetString().ShouldBe("Klacks remark");
        var values = body.RootElement.GetProperty("salaryItemValues");
        values.EnumerateObject().Select(p => p.Name).ShouldBe(["quantity"]);
        values.GetProperty("quantity").GetDecimal().ShouldBe(16.25m);
    }

    [TestCase(HttpStatusCode.BadRequest)]
    [TestCase(HttpStatusCode.Unauthorized)]
    [TestCase(HttpStatusCode.Forbidden)]
    [TestCase(HttpStatusCode.NotFound)]
    [TestCase(HttpStatusCode.TooManyRequests)]
    public async Task AddSalaryItem_DocumentedClientErrors_AreRejected(HttpStatusCode status)
    {
        _server.OnPost = _ => Error(status, "refused");

        var result = await Post();

        result.Outcome.ShouldBe(KlaraCallOutcome.Rejected);
        result.HttpStatus.ShouldBe((int)status);
        _server.PostCount.ShouldBe(1);
    }

    [TestCase(HttpStatusCode.InternalServerError)]
    [TestCase(HttpStatusCode.BadGateway)]
    [TestCase(HttpStatusCode.GatewayTimeout)]
    [TestCase(HttpStatusCode.Conflict)]
    [TestCase(HttpStatusCode.RequestTimeout)]
    [TestCase(HttpStatusCode.TemporaryRedirect)]
    public async Task AddSalaryItem_AnswersThatDoNotTellWhatHappened_AreUncertain(HttpStatusCode status)
    {
        _server.OnPost = _ => Error(status, "boom");

        var result = await Post();

        result.Outcome.ShouldBe(KlaraCallOutcome.Uncertain);
        _server.PostCount.ShouldBe(1);
    }

    [Test]
    public async Task AddSalaryItem_Timeout_IsUncertain_AndNotRepeated()
    {
        _server.OnPost = _ => throw new TaskCanceledException("timeout");

        var result = await Post();

        result.Outcome.ShouldBe(KlaraCallOutcome.Uncertain);
        result.HttpStatus.ShouldBeNull();
        _server.PostCount.ShouldBe(1);
    }

    [Test]
    public async Task AddSalaryItem_ConnectionFailure_IsUncertain()
    {
        _server.OnPost = _ => throw new HttpRequestException("reset");

        (await Post()).Outcome.ShouldBe(KlaraCallOutcome.Uncertain);
    }

    [Test]
    public async Task AddSalaryItem_TruncatedJson_IsUncertain()
    {
        _server.OnPost = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"id\": 5", System.Text.Encoding.UTF8, "application/json"),
        };

        (await Post()).Outcome.ShouldBe(KlaraCallOutcome.Uncertain);
    }

    [Test]
    public async Task AddSalaryItem_OkWithoutItemId_IsUncertain()
    {
        _server.OnPost = _ => Json(HttpStatusCode.OK, new { code = BaseCode });

        (await Post()).Outcome.ShouldBe(KlaraCallOutcome.Uncertain);
    }

    [Test]
    public async Task ACancellationByTheCaller_IsRethrown()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        _server.OnEmployees = () => throw new TaskCanceledException();

        await Should.ThrowAsync<OperationCanceledException>(
            () => Client(_server, Store(), _logs).ListEmployeesAsync(cts.Token));
    }

    [Test]
    public async Task NoResult_CarriesTheKey()
    {
        _server.OnPost = _ => Error(HttpStatusCode.Unauthorized, "bad key");

        var result = await Post();

        JsonSerializer.Serialize(result).ShouldNotContain(ApiKey);
    }

    private Task<Klacks.Api.Application.DTOs.Exports.Klara.KlaraCallResult<Klacks.Api.Application.DTOs.Exports.Klara.KlaraAddedSalaryItem>> Post() =>
        Client(_server, Store(), _logs).AddSalaryItemAsync(907, 1007, BaseCode, 8m, "r", CancellationToken.None);
}
