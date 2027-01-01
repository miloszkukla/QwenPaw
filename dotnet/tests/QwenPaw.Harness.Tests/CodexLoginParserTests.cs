using System.Text;
using System.Text.Json;
using Xunit;

namespace QwenPaw.Harness.Tests;

public sealed class CodexLoginParserTests
{
    private static CodexLoginStatus Check(int exitCode, string stdout, string stderr) =>
        CodexLoop.LoginStatusForExit(exitCode, CodexLoop.RecognizeLogin(Encoding.UTF8.GetBytes(stdout)),
            CodexLoop.RecognizeLogin(Encoding.UTF8.GetBytes(stderr)));

    [Theory]
    [InlineData(0, "Logged in using ChatGPT", CodexLoginStatus.ChatGpt)]
    [InlineData(0, " \tLogged in using ChatGPT\r\n", CodexLoginStatus.ChatGpt)]
    [InlineData(0, "Logged in using an API key - ***", CodexLoginStatus.ApiKey)]
    [InlineData(0, "Logged in using an API key - synthetic***value", CodexLoginStatus.ApiKey)]
    [InlineData(0, "API key configured - ***", CodexLoginStatus.ApiKey)]
    [InlineData(0, "API key configured - synthetic***value\nAuthentication is checked when you send a request.\n", CodexLoginStatus.ApiKey)]
    [InlineData(0, "API key configured - ***\r\nAuthentication is checked when you send a request.\r\n", CodexLoginStatus.ApiKey)]
    [InlineData(1, "Not logged in", CodexLoginStatus.SignedOut)]
    public void RecognizedStatusUsesOneCompleteStreamAndTheExpectedExitCode(int exitCode, string reply,
        CodexLoginStatus expected)
    {
        Assert.Equal(expected, Check(exitCode, reply, ""));
        Assert.Equal(expected, Check(exitCode, "\n", reply));
        Assert.Equal(CodexLoginStatus.Inconclusive, Check(exitCode == 0 ? 1 : 0, "", reply));
        Assert.Equal(CodexLoginStatus.Inconclusive, Check(2, reply, ""));
        Assert.Equal(CodexLoginStatus.Inconclusive, Check(exitCode, reply, reply));
        Assert.Equal(CodexLoginStatus.Inconclusive, Check(exitCode, reply, "unrelated"));
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(1, "")]
    [InlineData(1, "Error checking login status: Not logged in")]
    [InlineData(1, "Not logged in\nError reading account")]
    [InlineData(0, "Logged in using access token")]
    [InlineData(0, "Logged in using personal access token")]
    [InlineData(0, "Logged in using Amazon Bedrock API key")]
    [InlineData(0, "Logged in using workload identity\nAccount email: private@example.invalid")]
    [InlineData(0, "Logged in using ChatGPT for account owner")]
    [InlineData(0, "Logged in using ChatGPT\nNot logged in")]
    [InlineData(0, "Logged in using ChatGPT\nLogged in using ChatGPT")]
    [InlineData(0, "Logged in using ChatGPT\u0000")]
    [InlineData(0, "\u001b[33mLogged in using ChatGPT\u001b[0m")]
    [InlineData(0, "Logged in using an API key - ")]
    [InlineData(0, "API key configured - ")]
    [InlineData(0, "API key configured - ***\nLogged in using ChatGPT")]
    [InlineData(0, "API key configured - ***\rNot logged in")]
    [InlineData(0, "API key configured - ***\nAuthentication error")]
    [InlineData(0, "API key configured - two words")]
    [InlineData(0, "API key configured - ***\0")]
    [InlineData(0, "Logged in with example@example.invalid")]
    [InlineData(0, "API key saved.")]
    [InlineData(0, "Successfully logged in")]
    [InlineData(0, "Sign in with ChatGPT")]
    public void OtherAuthenticationModesFailuresAndAmbiguousOutputCannotBecomeARecognizedLogin(int code, string reply)
    {
        Assert.Equal(CodexLoginStatus.Inconclusive, Check(code, reply, ""));
        Assert.Equal(CodexLoginStatus.Inconclusive, Check(code, "", reply));
    }

    [Fact]
    public void BinaryOversizedAndConflictingSignalsRemainInconclusive()
    {
        byte[] binary = [.. "API key configured - "u8, 255, 254];
        Assert.Equal(CodexLoginStatus.Inconclusive, CodexLoop.RecognizeLogin(binary));
        var exact = "Logged in using ChatGPT".PadRight(4096);
        Assert.Equal(CodexLoginStatus.ChatGpt, Check(0, exact, ""));
        Assert.Equal(CodexLoginStatus.Inconclusive, Check(0, exact + " ", ""));
        Assert.Equal(CodexLoginStatus.Inconclusive, Check(0, "Logged in using ChatGPT", "Not logged in"));
        Assert.Equal(CodexLoginStatus.Inconclusive, Check(0, "Logged in using ChatGPT", "API key configured - ***"));
        Assert.Equal(CodexLoginStatus.Inconclusive, Check(0, "Logged in ", "using ChatGPT"));
    }

    [Fact]
    public void NoOutputTokensCanBeRecoveredFromThePublicResult()
    {
        var result = Check(0, "", "API key configured - PRIVATE_SYNTHETIC_VALUE");
        Assert.Equal(CodexLoginStatus.ApiKey, result);
        Assert.Equal("ApiKey", result.ToString());
        Assert.DoesNotContain("PRIVATE", JsonSerializer.Serialize(result));
    }
}
