// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Shared fixtures of the KLARA connector tests: an in-memory fake of KLARA's three payroll endpoints (never a real
/// network call; the handler answers every request itself and fails the test for an unknown path), a capturing logger
/// and builders for persons, entries and the mapping. The fake records each request with method, path, API key header
/// and body, and lets a test hook in before a POST is answered to check what the ledger held at that moment.
/// </summary>

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Klacks.Api.Application.Constants;
using Klacks.Api.Application.DTOs.Exports.Klara;
using Klacks.Api.Application.Interfaces.Exports.Klara;
using Klacks.Api.Domain.Models.Exports.Payroll;
using Klacks.Api.Infrastructure.Services.Exports.Klara;
using Microsoft.Extensions.Logging;

namespace Klacks.UnitTest.Application.Services.Exports.Klara;

public static class KlaraTestKit
{
    public const string ApiKey = "SENTINEL-KLARA-KEY-7c1f";
    public const string BaseCode = "1005";
    public const string SurchargeCode = "1100";
    public const string AbsenceCode = "1200";

    public static readonly Guid AbsenceId = Guid.Parse("6f0c5a52-31b8-4d5e-9a40-1c2f6b7d8e90");
    public static readonly DateOnly January = new(2027, 1, 1);
    public static readonly DateOnly JanuaryEnd = new(2027, 1, 31);

    public static KlaraWageTypeMappingDto Mapping() => new()
    {
        BaseHours = new KlaraWageTypeTargetDto { Code = BaseCode, Unit = PayrollQuantityUnit.Hours },
        SurchargeHours = new KlaraWageTypeTargetDto { Code = SurchargeCode, Unit = PayrollQuantityUnit.Hours },
        Absences = new Dictionary<Guid, KlaraWageTypeTargetDto>
        {
            [AbsenceId] = new() { Code = AbsenceCode, Unit = PayrollQuantityUnit.Days },
        },
    };

    public static PayrollEmployee Person(int idNumber, string name, params PayrollDayEntry[] entries) => new()
    {
        ClientId = Guid.NewGuid(),
        IdNumber = idNumber,
        FullName = name,
        FirstName = name,
        LastName = name,
        Entries = entries.ToList(),
    };

    public static PayrollDayEntry Hours(DateOnly date, decimal quantity) =>
        new() { Date = date, Kind = PayrollEntryKind.WorkHours, Quantity = quantity, Unit = PayrollQuantityUnit.Hours };

    public static PayrollDayEntry Surcharge(DateOnly date, decimal quantity) =>
        new() { Date = date, Kind = PayrollEntryKind.Surcharge, Quantity = quantity, Unit = PayrollQuantityUnit.Hours };

    public static PayrollDayEntry AbsenceDays(DateOnly date, decimal quantity) => new()
    {
        Date = date,
        Kind = PayrollEntryKind.Absence,
        Quantity = quantity,
        Unit = PayrollQuantityUnit.Days,
        AbsenceId = AbsenceId,
    };

    public static object Employee(long id, string number, string status = "ACTIVE", string? personnelNumber = null) => new
    {
        id,
        firstName = "First" + id,
        lastName = "Last" + id,
        employeeNumber = number,
        personnelNumber = personnelNumber ?? "P-" + id,
        status,
    };

    public static object Addable(long employeeId, DateOnly month, params object[] items) => new
    {
        employeeId,
        contractId = 900 + employeeId,
        payslipId = 1000 + employeeId,
        periodFrom = new DateTime(month.Year, month.Month, 1, 0, 0, 0, DateTimeKind.Utc),
        salaryItems = items,
    };

    public static object Item(string code, string editableFields = "baseValue,quantity", bool duplicatable = true) =>
        new { code, name = code, description = code, editableFields, duplicatable };

    public static object[] AllItems() =>
        [Item(BaseCode), Item(SurchargeCode, "quantity"), Item(AbsenceCode, "quantity", duplicatable: false)];

    public static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
    };

    public static HttpResponseMessage Error(HttpStatusCode status, string message) =>
        Json(status, new { uuid = "err-" + (int)status, createdTime = "2027-01-01T00:00:00Z", code = "X", message });

    public static IKlaraConnectorSettingsStore Store(
        KlaraWageTypeMappingDto? mapping = null,
        KlaraEmployeeNumberField field = KlaraEmployeeNumberField.EmployeeNumber,
        bool apiKeySet = true)
    {
        var store = Substitute.For<IKlaraConnectorSettingsStore>();
        store.GetConfigurationAsync(Arg.Any<CancellationToken>())
            .Returns(new KlaraConnectorConfiguration(apiKeySet, field, mapping ?? Mapping(), false));
        store.GetApiKeyAsync(Arg.Any<CancellationToken>()).Returns(apiKeySet ? ApiKey : null);
        return store;
    }

    public static KlaraPayrollClient Client(FakeKlaraServer server, IKlaraConnectorSettingsStore store, CapturingLoggerProvider? logs = null)
    {
        var http = new HttpClient(server, disposeHandler: false) { BaseAddress = new Uri(KlaraConnectorConstants.BaseUrl) };
        var factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs ?? new CapturingLoggerProvider()));
        return new KlaraPayrollClient(http, store, factory.CreateLogger<KlaraPayrollClient>());
    }

    public sealed record RecordedRequest(HttpMethod Method, string PathAndQuery, string? ApiKeyHeader, string? Body, string Host);

    public sealed class FakeKlaraServer : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        public Func<HttpResponseMessage> OnEmployees { get; set; } = () => Json(HttpStatusCode.OK, Array.Empty<object>());

        public Func<long, string, HttpResponseMessage> OnAddable { get; set; } =
            (_, _) => Error(HttpStatusCode.NotFound, "no payslip");

        public Func<string, HttpResponseMessage> OnPost { get; set; } =
            _ => Json(HttpStatusCode.OK, new { id = 1, code = BaseCode });

        public Action<string>? BeforePost { get; set; }

        public int PostCount => Requests.Count(r => r.Method == HttpMethod.Post);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var key = request.Headers.TryGetValues(KlaraConnectorConstants.ApiKeyHeader, out var values) ? values.Single() : null;
            var uri = request.RequestUri!;
            Requests.Add(new RecordedRequest(request.Method, uri.PathAndQuery, key, body, uri.Host));

            var path = uri.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/employees/short-info", StringComparison.Ordinal))
            {
                return OnEmployees();
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/addable-salary-items", StringComparison.Ordinal))
            {
                var segments = path.Split('/');
                var employeeId = long.Parse(segments[^2]);
                var month = Uri.UnescapeDataString(uri.Query.Split('=')[1]);
                return OnAddable(employeeId, month);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/salary-items", StringComparison.Ordinal))
            {
                BeforePost?.Invoke(body!);
                return OnPost(body!);
            }

            throw new AssertionException($"Unexpected KLARA call {request.Method} {path}");
        }
    }

    public sealed record CapturedEntry(string Category, LogLevel Level, string Message, Exception? Exception);

    public sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<CapturedEntry> _entries = new();

        public IReadOnlyCollection<CapturedEntry> Entries => _entries.ToArray();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _entries);

        public ILogger<T> CreateLogger<T>() =>
            LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(this)).CreateLogger<T>();

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(string category, ConcurrentQueue<CapturedEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                entries.Enqueue(new CapturedEntry(category, logLevel, formatter(state, exception), exception));
        }
    }

    public sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
