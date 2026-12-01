// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

using Klacks.Api.Application.Configuration;
using Klacks.Api.Application.Handlers.Authentification;
using Klacks.Api.Application.Queries.Authentification;
using Microsoft.Extensions.Options;

namespace Klacks.UnitTest.OAuth;

[TestFixture]
public class GetMcpEndpointQueryHandlerTests
{
    [TestCase("https://klacks.example.com/", "https://klacks.example.com/mcp")]
    [TestCase("https://klacks.example.com", "https://klacks.example.com/mcp")]
    [TestCase("https://localhost:5001//", "https://localhost:5001/mcp")]
    public async Task Handle_ReturnsPublicBaseUrlWithoutTrailingSlashPlusMcpRoute(string publicBaseUrl, string expected)
    {
        var handler = new GetMcpEndpointQueryHandler(
            Options.Create(new McpPublicEndpointOptions { PublicBaseUrl = publicBaseUrl }));

        var endpoint = await handler.Handle(new GetMcpEndpointQuery(), CancellationToken.None);

        endpoint.Url.ShouldBe(expected);
    }

    [Test]
    public async Task Handle_WithoutConfiguration_ReturnsTheDevelopmentDefault()
    {
        var handler = new GetMcpEndpointQueryHandler(Options.Create(new McpPublicEndpointOptions()));

        var endpoint = await handler.Handle(new GetMcpEndpointQuery(), CancellationToken.None);

        endpoint.Url.ShouldBe("https://localhost:5001/mcp");
    }

    [TestCase("")]
    [TestCase("/")]
    [TestCase("///")]
    public async Task Handle_WithEmptyPublicBaseUrl_ReturnsTheBareRelativeRouteWithoutFallingBackToTheDefault(string publicBaseUrl)
    {
        var handler = new GetMcpEndpointQueryHandler(
            Options.Create(new McpPublicEndpointOptions { PublicBaseUrl = publicBaseUrl }));

        var endpoint = await handler.Handle(new GetMcpEndpointQuery(), CancellationToken.None);

        endpoint.Url.ShouldBe(McpPublicEndpointOptions.RoutePattern);
    }
}
