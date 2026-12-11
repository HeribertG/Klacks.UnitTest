// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Pins the second line behind the reverse proxy for /internal: a request to a path under /internal that carries one
/// of the proxy headers is answered with 404 and does not reach the pipeline, whatever the case of the path; the same
/// path without such a header (the updater calling the API container directly) passes, and so do other paths with a
/// proxy header, including /api/internal/... and names that only start with the same letters. The last test pins
/// that Program.cs registers the middleware between the forwarded-headers middleware and routing.
/// </summary>

using System.Net;
using Klacks.Api.Presentation.Authentication;
using Klacks.UnitTest.TestHelpers;
using Microsoft.AspNetCore.Http;

namespace Klacks.UnitTest.Presentation.Authentication;

[TestFixture]
public class InternalPathProxyGuardMiddlewareTests
{
    private const string ContainerNetworkAddress = "172.18.0.5";
    private const string ClientAddress = "203.0.113.7";
    private const string RealIpHeader = "X-Real-IP";
    private const string DeepHealthPath = "/internal/health/deep";
    private const string ForwardedHeadersRegistration = "app.UseForwardedHeaders(";
    private const string GuardRegistration = "app.UseMiddleware<InternalPathProxyGuardMiddleware>();";
    private const string RoutingRegistration = "app.UseRouting();";
    private const string ProgramFileName = "Program.cs";

    private static async Task<(int StatusCode, bool ReachedPipeline)> Send(string path, string? proxyHeader)
    {
        var reachedPipeline = false;
        var middleware = new InternalPathProxyGuardMiddleware(_ =>
        {
            reachedPipeline = true;
            return Task.CompletedTask;
        });
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(ContainerNetworkAddress);
        context.Request.Path = path;
        if (proxyHeader is not null)
        {
            context.Request.Headers[proxyHeader] = ClientAddress;
        }

        await middleware.InvokeAsync(context);

        return (context.Response.StatusCode, reachedPipeline);
    }

    [TestCase("X-Real-IP")]
    [TestCase("X-Forwarded-For")]
    [TestCase("X-Original-For")]
    [TestCase("Forwarded")]
    public async Task InternalPath_WithAProxyHeader_IsAnsweredWith404(string proxyHeader)
    {
        var (statusCode, reachedPipeline) = await Send(DeepHealthPath, proxyHeader);

        statusCode.ShouldBe(StatusCodes.Status404NotFound);
        reachedPipeline.ShouldBeFalse();
    }

    [TestCase("/Internal/health/deep")]
    [TestCase("/INTERNAL/HEALTH/DEEP")]
    [TestCase("/internal")]
    [TestCase("/internal/")]
    public async Task InternalPath_InAnyCase_WithAProxyHeader_IsAnsweredWith404(string path)
    {
        var (statusCode, reachedPipeline) = await Send(path, RealIpHeader);

        statusCode.ShouldBe(StatusCodes.Status404NotFound);
        reachedPipeline.ShouldBeFalse();
    }

    [Test]
    public async Task InternalPath_CalledDirectlyWithoutProxyHeader_Passes()
    {
        var (statusCode, reachedPipeline) = await Send(DeepHealthPath, proxyHeader: null);

        reachedPipeline.ShouldBeTrue();
        statusCode.ShouldBe(StatusCodes.Status200OK);
    }

    [TestCase("/api/internal/Database")]
    [TestCase("/internals")]
    [TestCase("/internal-notes")]
    [TestCase("/health")]
    [TestCase("/api/backend/Version")]
    public async Task OtherPath_WithAProxyHeader_Passes(string path)
    {
        var (statusCode, reachedPipeline) = await Send(path, RealIpHeader);

        reachedPipeline.ShouldBeTrue();
        statusCode.ShouldBe(StatusCodes.Status200OK);
    }

    [Test]
    public void Program_RegistersTheGuardAfterForwardedHeadersAndBeforeRouting()
    {
        var program = CSharpSourceBlanker.BlankCommentsAndStrings(
            File.ReadAllText(Path.Combine(RepositoryRootLocator.ApiProject, ProgramFileName)));

        var forwardedHeaders = program.IndexOf(ForwardedHeadersRegistration, StringComparison.Ordinal);
        var guard = program.IndexOf(GuardRegistration, StringComparison.Ordinal);
        var routing = program.IndexOf(RoutingRegistration, StringComparison.Ordinal);

        forwardedHeaders.ShouldBeGreaterThanOrEqualTo(0);
        guard.ShouldBeGreaterThan(forwardedHeaders);
        routing.ShouldBeGreaterThan(guard);
    }
}
