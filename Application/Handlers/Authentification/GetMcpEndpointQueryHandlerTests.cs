// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// The AI tools card shows exactly the address the OAuth metadata announces: the configured public base URL
/// without a trailing slash plus the MCP route.
/// </summary>

using Klacks.Api.Application.Configuration;
using Klacks.Api.Application.Handlers.Authentification;
using Klacks.Api.Application.Queries.Authentification;
using Microsoft.Extensions.Options;

namespace Klacks.UnitTest.Application.Handlers.Authentification;

[TestFixture]
public class GetMcpEndpointQueryHandlerTests
{
    [TestCase("https://klacks.example.com", "https://klacks.example.com/mcp")]
    [TestCase("https://klacks.example.com/", "https://klacks.example.com/mcp")]
    [TestCase("https://klacks.example.com///", "https://klacks.example.com/mcp")]
    public async Task Handle_ReturnsPublicBaseUrlWithoutTrailingSlashPlusMcpRoute(string baseUrl, string expected)
    {
        var options = Options.Create(new McpPublicEndpointOptions { PublicBaseUrl = baseUrl });
        var handler = new GetMcpEndpointQueryHandler(options);

        var result = await handler.Handle(new GetMcpEndpointQuery(), CancellationToken.None);

        result.Url.ShouldBe(expected);
    }

    [Test]
    public async Task Handle_WithDefaultOptions_ReturnsTheLocalDefaultAddress()
    {
        var handler = new GetMcpEndpointQueryHandler(Options.Create(new McpPublicEndpointOptions()));

        var result = await handler.Handle(new GetMcpEndpointQuery(), CancellationToken.None);

        result.Url.ShouldBe(McpPublicEndpointOptions.DefaultPublicBaseUrl + McpPublicEndpointOptions.RoutePattern);
    }
}
