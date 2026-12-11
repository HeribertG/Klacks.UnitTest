// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Guard for the reverse-proxy templates in front of klacks-api: /internal/ (the unauthenticated deep health check of
/// the updater) is for callers inside the container network, so every nginx server block that proxies to klacks-api
/// must answer that path itself with 404, and the templates must not announce the nginx version (server_tokens off).
/// The block on port 5443 proxies everything to klacks-api with location /, which made /internal/health/deep reachable
/// from outside before this rule existed.
///
/// Checked per template (on-prem and prod): server_tokens off; outside comments, and in every server block with a
/// proxy_pass to klacks-api one regex location with the case-insensitive modifier whose body only returns 404. The
/// location's pattern is taken from the template and run against sample paths, because the API matches routes without
/// regard to case and a case-sensitive prefix location would let /Internal/ through.
///
/// Not covered: whether the configuration is valid nginx syntax and how nginx orders regex against prefix locations
/// (regex wins unless a prefix location carries ^~ or =; nginx -t and a request against a running proxy show that).
/// </summary>

using System.Text.RegularExpressions;
using Klacks.UnitTest.TestHelpers;

namespace Klacks.UnitTest.Architecture;

[TestFixture]
public class NginxInternalPathGuardTests
{
    private const string ApiUpstreamProxyPass = "proxy_pass http://klacks-api";
    private const string ServerTokensOff = "server_tokens off;";
    private const string NotFoundBody = "return 404;";

    private static readonly string[] OnPremTemplateSegments = ["deploy", "onprem", "nginx", "nginx.onprem.conf.template"];
    private static readonly string[] ProdTemplateSegments = ["deploy", "nginx-proxy", "nginx.conf.template"];

    private static readonly string[] BlockedPaths =
    [
        "/internal/health/deep",
        "/Internal/health/deep",
        "/INTERNAL/HEALTH/DEEP",
        "/internal/",
        "/internal",
    ];

    private static readonly string[] OpenPaths =
    [
        "/",
        "/api/backend/Version",
        "/api/internal/health/deep",
        "/internals",
        "/internal-notes",
        "/health",
    ];

    private static readonly Regex CommentPattern = new(@"#[^\n]*", RegexOptions.Compiled);
    private static readonly Regex ServerBlockStart = new(@"(?m)^\s*server\s*\{", RegexOptions.Compiled);
    private static readonly Regex CaseInsensitiveRegexLocation = new(
        @"location\s+~\*\s+(?<pattern>\S+)\s*\{(?<body>[^{}]*)\}", RegexOptions.Compiled);

    private static IEnumerable<TestCaseData> Templates()
    {
        yield return new TestCaseData((object)OnPremTemplateSegments).SetArgDisplayNames("onprem");
        yield return new TestCaseData((object)ProdTemplateSegments).SetArgDisplayNames("prod");
    }

    [TestCaseSource(nameof(Templates))]
    public void Template_MustNotAnnounceTheNginxVersion(string[] templateSegments)
    {
        ReadWithoutComments(templateSegments).ShouldContain(ServerTokensOff);
    }

    [TestCaseSource(nameof(Templates))]
    public void EveryServerBlockThatProxiesToTheApi_MustAnswerInternalPathsItself(string[] templateSegments)
    {
        var apiServerBlocks = ReadServerBlocks(templateSegments)
            .Where(block => block.Contains(ApiUpstreamProxyPass, StringComparison.Ordinal))
            .ToList();

        apiServerBlocks.ShouldNotBeEmpty("the template has no server block that proxies to klacks-api, so the guard would check nothing.");

        foreach (var block in apiServerBlocks)
        {
            var guards = CaseInsensitiveRegexLocation.Matches(block)
                .Where(match => match.Groups["body"].Value.Trim() == NotFoundBody)
                .Select(match => new Regex(match.Groups["pattern"].Value, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                .ToList();

            guards.ShouldNotBeEmpty("a server block proxies to klacks-api but has no 'location ~* ... { return 404; }' for /internal/.");

            foreach (var path in BlockedPaths)
            {
                guards.Any(guard => guard.IsMatch(path)).ShouldBeTrue($"{path} must be answered with 404 by nginx.");
            }

            foreach (var path in OpenPaths)
            {
                guards.Any(guard => guard.IsMatch(path)).ShouldBeFalse($"{path} must not be caught by the /internal/ rule.");
            }
        }
    }

    private static string ReadWithoutComments(string[] templateSegments)
    {
        var path = Path.Combine(RepositoryRootLocator.ApiProject, Path.Combine(templateSegments));
        return CommentPattern.Replace(File.ReadAllText(path), string.Empty);
    }

    private static List<string> ReadServerBlocks(string[] templateSegments)
    {
        var content = ReadWithoutComments(templateSegments);
        var blocks = new List<string>();

        foreach (Match start in ServerBlockStart.Matches(content))
        {
            var open = content.IndexOf('{', start.Index);
            var depth = 1;
            var index = open + 1;
            while (index < content.Length && depth > 0)
            {
                depth += content[index] switch
                {
                    '{' => 1,
                    '}' => -1,
                    _ => 0,
                };
                index++;
            }

            blocks.Add(content[open..index]);
        }

        return blocks;
    }
}
