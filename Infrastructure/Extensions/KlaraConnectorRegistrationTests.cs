// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Pins the KLARA HttpClient registration through the real AddKlaraPayrollConnector and AddRedactedHttpClientLogging:
/// fixed base address, explicit timeout, a primary SocketsHttpHandler that does not follow redirects, and no handler in
/// the chain besides the framework's lifetime and logging handlers - in particular no retry, resilience or Polly
/// handler, because adding a KLARA salary item is not idempotent. Also guards that the base address is a compile-time
/// constant and that no setting can change it (no SSRF surface).
/// </summary>

using System.Reflection;
using Klacks.Api.Application.Constants;
using Klacks.Api.Infrastructure.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SettingKeys = Klacks.Api.Application.Constants.Settings;

namespace Klacks.UnitTest.Infrastructure.Extensions;

[TestFixture]
public class KlaraConnectorRegistrationTests
{
    private static readonly string[] ForbiddenHandlerNameParts = ["Retry", "Resilience", "Polly", "Policy", "Hedging"];

    [Test]
    public void BaseUrl_IsACompileTimeConstant_PointingAtKlaraProduction()
    {
        var field = typeof(KlaraConnectorConstants).GetField(
            nameof(KlaraConnectorConstants.BaseUrl), BindingFlags.Public | BindingFlags.Static)!;

        field.IsLiteral.ShouldBeTrue("the KLARA base address must be a const, not a configurable value");
        KlaraConnectorConstants.BaseUrl.ShouldBe("https://api.klara.ch/");
    }

    [Test]
    public void NoSettingKey_CanCarryAKlaraAddress()
    {
        var klaraKeys = typeof(SettingKeys)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.Name.StartsWith("KLARA_", StringComparison.Ordinal))
            .Select(f => f.Name)
            .ToList();

        klaraKeys.ShouldBe(
            ["KLARA_API_KEY", "KLARA_EMPLOYEE_NUMBER_FIELD", "KLARA_WAGE_TYPE_MAPPING"],
            ignoreOrder: true);
    }

    [Test]
    public void ApiPaths_AreRelative()
    {
        foreach (var path in new[]
                 {
                     KlaraConnectorConstants.EmployeesShortInfoPath,
                     KlaraConnectorConstants.AddableSalaryItemsPathFormat,
                     KlaraConnectorConstants.AddSalaryItemPathFormat,
                 })
        {
            path.ShouldNotContain("://");
            path.ShouldNotStartWith("/");
        }
    }

    [Test]
    public void KlaraClient_HasTheFixedAddressAndTimeout()
    {
        using var provider = BuildProvider();
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(KlaraConnectorConstants.HttpClientName);

        client.BaseAddress.ShouldBe(new Uri(KlaraConnectorConstants.BaseUrl));
        client.Timeout.ShouldBe(TimeSpan.FromSeconds(KlaraConnectorConstants.RequestTimeoutSeconds));
        client.MaxResponseContentBufferSize.ShouldBe(KlaraConnectorConstants.MaxResponseBytes);
    }

    [Test]
    public void KlaraHandlerChain_HasNoRetryHandler_AndDoesNotFollowRedirects()
    {
        using var provider = BuildProvider();
        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(KlaraConnectorConstants.HttpClientName);

        var chain = new List<HttpMessageHandler>();
        for (HttpMessageHandler? current = handler; current is not null; current = (current as DelegatingHandler)?.InnerHandler)
        {
            chain.Add(current);
        }

        foreach (var delegating in chain.OfType<DelegatingHandler>())
        {
            var type = delegating.GetType();
            type.Assembly.GetName().Name.ShouldBe("Microsoft.Extensions.Http", $"unexpected handler {type.FullName} in the KLARA chain");
            ForbiddenHandlerNameParts.ShouldAllBe(part => !type.Name.Contains(part, StringComparison.OrdinalIgnoreCase));
        }

        var primary = chain.Last().ShouldBeOfType<SocketsHttpHandler>();
        primary.AllowAutoRedirect.ShouldBeFalse();
    }

    private static ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddRedactedHttpClientLogging();
        services.AddKlaraPayrollConnector();
        return services.BuildServiceProvider();
    }
}
