// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Pins the start-up report on the configured setup code: no line for a missing or a usable code, exactly one warning
/// for a code below the minimum length and one for a code beyond the input cap, and never the code itself in the log.
/// </summary>

using Klacks.Api.Application.Constants;
using Klacks.Api.Domain.Helpers;
using Klacks.Api.Infrastructure.Services;
using Klacks.UnitTest.TestHelpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Klacks.UnitTest.Infrastructure.Services;

[TestFixture]
public class FirstStartSetupCodeStartupReporterTests
{
    private const string UsableCode = "ABCD-EFGH-JK23";
    private const string ShortCode = "QWRT-5678";
    private const string TooShortFragment = "ignored";
    private const string TooLongFragment = "longer than";

    private static async Task<List<RecordedLogEntry>> ReportFor(string? configuredCode)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [DeploymentConstants.FirstStartCodeConfigKey] = configuredCode,
            })
            .Build();
        var logger = new RecordingLogger<FirstStartSetupCodeStartupReporter>();
        var sut = new FirstStartSetupCodeStartupReporter(configuration, logger);

        await sut.StartAsync(CancellationToken.None);
        await sut.StopAsync(CancellationToken.None);

        return logger.Entries;
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" - ")]
    [TestCase(UsableCode)]
    public async Task MissingOrUsableCode_LogsNothing(string? configuredCode)
    {
        (await ReportFor(configuredCode)).ShouldBeEmpty();
    }

    [Test]
    public async Task CodeBelowTheMinimum_LogsOneWarningWithoutTheCode()
    {
        var entries = await ReportFor(ShortCode);

        entries.Count.ShouldBe(1);
        entries[0].Level.ShouldBe(LogLevel.Warning);
        entries[0].Message.ShouldContain(TooShortFragment);
        entries[0].Message.ShouldNotContain(ShortCode);
        entries[0].Message.ShouldNotContain(ShortCode.Replace("-", string.Empty, StringComparison.Ordinal));
    }

    [Test]
    public async Task CodeBeyondTheInputCap_LogsOneWarningWithoutTheCode()
    {
        var longCode = new string('Z', FirstStartSetupCode.MaxSuppliedLength + 1);

        var entries = await ReportFor(longCode);

        entries.Count.ShouldBe(1);
        entries[0].Level.ShouldBe(LogLevel.Warning);
        entries[0].Message.ShouldContain(TooLongFragment);
        entries[0].Message.ShouldNotContain(longCode);
    }
}
