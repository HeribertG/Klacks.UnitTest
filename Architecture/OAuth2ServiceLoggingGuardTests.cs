// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Guard for the log lines of OAuth2Service: an answer of an identity provider is personal data (e-mail address,
/// names, picture) or may echo a token, so no log call at any level may carry a response body other than through
/// OAuth2ErrorBodySummary.Describe (error and error_description only, otherwise the length), none may carry a name
/// or picture field at all, and an e-mail address is logged only through MaskEmail(). A second test pins that the
/// service reads the user info through OAuth2UserInfoParser, the only place that fills EmailVerified; without that
/// call the callback handler's email_verified refusal would never see a value.
///
/// A source scan is used because OAuth2Service builds its own HttpClient (certificate rule for private hosts) and
/// cannot be driven with a fake handler. Comments and string literals are blanked, every _logger.Log{Level}( call is
/// extracted with balanced parentheses and its argument text is checked.
///
/// Scope note - what this guard does NOT cover: other classes, a response body carried in a variable with another
/// name than "content", and an exception object passed to LogError (its message is the framework's, not the body).
/// </summary>

using System.Text.RegularExpressions;
using Klacks.UnitTest.TestHelpers;

namespace Klacks.UnitTest.Architecture;

[TestFixture]
public class OAuth2ServiceLoggingGuardTests
{
    private const int MinimumExtractedLogCalls = 5;
    private const string SummarisedBodyCall = "OAuth2ErrorBodySummary.Describe(content)";
    private const int MinimumSummarisedBodyCalls = 2;
    private const string MaskedEmailCall = ".Email.MaskEmail()";
    private const string ParserCall = "OAuth2UserInfoParser.Parse(";
    private const string HandBuiltUserInfo = "new OAuth2UserInfo";

    private static readonly string[] ServiceSegments = ["Infrastructure", "Services", "Identity", "OAuth2Service.cs"];

    private static readonly Regex LogCallStart = new(
        @"_logger\.Log(?<level>Trace|Debug|Information|Warning|Error|Critical)\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ResponseBody = new(@"\bcontent\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PersonalField = new(
        @"\.(Name|GivenName|FamilyName|Picture)\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex EmailField = new(@"\.Email\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    [Test]
    public void LogCalls_MustNotCarryUserInfoBodiesNamesOrUnmaskedEmails()
    {
        var calls = ExtractLogCalls();

        calls.Count.ShouldBeGreaterThanOrEqualTo(
            MinimumExtractedLogCalls,
            "too few log calls were extracted from OAuth2Service.cs, so a green result would prove nothing.");

        var violations = new List<string>();
        foreach (var (level, arguments) in calls)
        {
            if (ResponseBody.Matches(arguments).Count != CountOccurrences(arguments, SummarisedBodyCall))
            {
                violations.Add($"Log{level} carries a raw response body: {arguments}");
            }

            if (PersonalField.IsMatch(arguments))
            {
                violations.Add($"Log{level} carries a name or picture field: {arguments}");
            }

            if (EmailField.Matches(arguments).Count != CountOccurrences(arguments, MaskedEmailCall))
            {
                violations.Add($"Log{level} carries an e-mail address without MaskEmail(): {arguments}");
            }
        }

        violations.ShouldBeEmpty();
        calls.Sum(call => CountOccurrences(call.Arguments, SummarisedBodyCall)).ShouldBeGreaterThanOrEqualTo(
            MinimumSummarisedBodyCalls,
            "the failed token exchange and the failed user-info request must log the provider's error through OAuth2ErrorBodySummary.");
    }

    [Test]
    public void UserInfo_IsBuiltByTheParserThatCarriesEmailVerified()
    {
        var code = ReadServiceCode();

        code.ShouldContain(ParserCall, Case.Sensitive, "OAuth2Service must read the user info through OAuth2UserInfoParser.");
        code.ShouldNotContain(
            HandBuiltUserInfo,
            Case.Sensitive,
            "OAuth2Service builds an OAuth2UserInfo by hand; such an object carries no email_verified value.");
    }

    private static string ReadServiceCode()
    {
        var path = Path.Combine(RepositoryRootLocator.ApiProject, Path.Combine(ServiceSegments));
        return CSharpSourceBlanker.BlankCommentsAndStrings(File.ReadAllText(path));
    }

    private static List<(string Level, string Arguments)> ExtractLogCalls()
    {
        var code = ReadServiceCode();
        var calls = new List<(string Level, string Arguments)>();

        foreach (Match match in LogCallStart.Matches(code))
        {
            var start = match.Index + match.Length;
            var depth = 1;
            var index = start;
            while (index < code.Length && depth > 0)
            {
                depth += code[index] switch
                {
                    '(' => 1,
                    ')' => -1,
                    _ => 0,
                };
                index++;
            }

            calls.Add((match.Groups["level"].Value, code[start..(index - 1)]));
        }

        return calls;
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = text.IndexOf(value, StringComparison.Ordinal);
        while (index >= 0)
        {
            count++;
            index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal);
        }

        return count;
    }
}
