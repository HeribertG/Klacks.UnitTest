// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Pins the "not live verified" rule of the export formats: every formatter of the order and payroll family
/// appears in the format catalog with its live-verified flag taken from ExportVerificationConstants, no format
/// is live-verified today (owner decision 2026-12-12: a format loses the warning only once a real import into the
/// target program is documented), and every key ever added to the verified set names an existing format.
/// </summary>
using Klacks.Api.Application.Constants;
using Klacks.Api.Domain.Interfaces.Exports;
using Klacks.Api.Domain.Interfaces.Settings;
using Klacks.Api.Infrastructure.Services.Exports;
using NSubstitute;
using Shouldly;

namespace Klacks.UnitTest.Infrastructure.Services.Exports;

[TestFixture]
public class ExportLiveVerificationTests
{
    private static List<T> CreateAll<T>() =>
        typeof(CsvExportFormatter).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(T).IsAssignableFrom(type))
            .Select(type => (T)Activator.CreateInstance(type)!)
            .ToList();

    [Test]
    public async Task EveryRegisteredFormatter_AppearsInTheCatalog_NotLiveVerified()
    {
        var orderFormatters = CreateAll<IExportFormatter>();
        var payrollFormatters = CreateAll<IPayrollExportFormatter>();
        var policy = new ExportFormatPolicy(orderFormatters, payrollFormatters, Substitute.For<ISettingsReader>());

        var catalog = await policy.GetCatalogAsync(CancellationToken.None);

        var expectedKeys = orderFormatters.Select(f => f.FormatKey).Concat(payrollFormatters.Select(f => f.FormatKey)).ToList();
        expectedKeys.ShouldNotBeEmpty();
        catalog.Select(r => r.Key).ShouldBe(expectedKeys, ignoreOrder: true);
        foreach (var resource in catalog)
        {
            resource.LiveVerified.ShouldBe(
                ExportVerificationConstants.IsLiveVerified(resource.Key),
                $"'{resource.Key}' must take its live-verified flag from ExportVerificationConstants.");
            resource.LiveVerified.ShouldBeFalse($"'{resource.Key}' is shown as live verified although no import is documented.");
        }
    }

    [Test]
    public void NoFormatIsLiveVerifiedYet()
    {
        ExportVerificationConstants.LiveVerifiedFormatKeys.ShouldBeEmpty(
            "No export format has a documented import into its real target program (owner decision 2026-12-12). " +
            "Adding a key removes the 'not live verified' warning for that format: document the import first, " +
            "then update this pin, the Klacksy nugget 47 and exports.md in the same change.");
    }

    [Test]
    public void EveryLiveVerifiedKey_NamesAnExistingFormat()
    {
        var knownKeys = CreateAll<IExportFormatter>().Select(f => f.FormatKey)
            .Concat(CreateAll<IPayrollExportFormatter>().Select(f => f.FormatKey))
            .Concat(CreateAll<IClientPeriodExportFormatter>().Select(f => ExportOverrideConstants.ClientPeriodFormatKeyPrefix + f.FormatKey))
            .ToHashSet(StringComparer.Ordinal);

        ExportVerificationConstants.LiveVerifiedFormatKeys.Except(knownKeys).ShouldBeEmpty(
            "A live-verified key names no registered export format; a typo would leave the real format warned.");
    }
}
