using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Variables.Tests;

public sealed class ShellVariableTests : VariableFixture
{
    private static ProcessStartInfo Prepared()
    {
        var info = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true
        };
        info.Environment.Clear();
        return info;
    }

    [Fact]
    public async Task SelectionIsExplicitPersistedAndCanBeNarrowedPerLaunch()
    {
        await Store.UpdateAsync(new Dictionary<string, string>
        {
            ["ONLY_CONNECTOR"] = "connector value", ["ONE"] = "one value", ["TWO"] = "two value"
        }, cancellationToken: Ct);
        using var initial = await Store.ShellAsync(Ct);
        Assert.Equal(0, initial.Count);
        await Store.SelectShellAsync(["TWO", "ONE"], cancellationToken: Ct);
        using var restart = new VariableStore(Folder, Agent, Key);
        using var all = await restart.ShellAsync(Ct);
        Assert.Equal(["ONE", "TWO"], all.Names);
        using var some = await restart.ShellForAsync(["TWO"], Ct);
        Assert.Equal(["TWO"], some.Names);
        var info = Prepared();
        info.Environment["PATH"] = "/bin";
        some.ApplyTo(info);
        Assert.Equal(["PATH", "TWO"], info.Environment.Keys.Order());
        Assert.Equal("two value", info.Environment["TWO"]);
        Assert.Equal("connector value", await restart.ReadAsync("ONLY_CONNECTOR", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => restart.ShellForAsync(["ONLY_CONNECTOR"], Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => restart.ShellForAsync(["MISSING"], Ct));
        using var empty = await restart.ShellForAsync([], Ct);
        Assert.Empty(empty.Names);
        Assert.Empty(initial.Names);
    }

    [Fact]
    public async Task RealChildReceivesOnlySelectedValuesAndBothStreamsAreRedacted()
    {
        const string exported = "SYNTHETIC_9Z3_PAW_VISIBLE";
        const string omitted = "SYNTHETIC_9Z3_PAW_PRIVATE";
        Assert.Null(Environment.GetEnvironmentVariable(exported));
        await Store.SetAsync(exported, Value, true, cancellationToken: Ct);
        await Store.SetAsync(omitted, "local-only", cancellationToken: Ct);
        using var lease = await Store.ShellAsync(Ct);
        var info = Prepared();
        info.WorkingDirectory = Root.FullName;
        if (OperatingSystem.IsWindows())
        {
            info.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            info.Environment["SYSTEMROOT"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            info.Arguments = $"/d /s /c \"echo %{exported}% & echo %{exported}% 1>&2 & if defined {omitted} exit 9\"";
        }
        else
        {
            info.FileName = "/bin/sh";
            info.Environment["PATH"] = "/usr/bin:/bin";
            info.Environment["HOME"] = Root.FullName;
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("printf '%s' \"$SYNTHETIC_9Z3_PAW_VISIBLE\"; " +
                "printf '%s' \"$SYNTHETIC_9Z3_PAW_VISIBLE\" >&2; test -z \"$SYNTHETIC_9Z3_PAW_PRIVATE\"");
        }
        lease.ApplyTo(info);
        Assert.False(info.Environment.ContainsKey(omitted));
        Assert.DoesNotContain(Value, info.Arguments);
        Assert.DoesNotContain(info.ArgumentList, item => item.Contains(Value, StringComparison.Ordinal));
        using var child = Process.Start(info)!;
        child.StandardInput.Close();
        string stdout = await child.StandardOutput.ReadToEndAsync(Ct);
        string stderr = await child.StandardError.ReadToEndAsync(Ct);
        await child.WaitForExitAsync(Ct);
        Assert.Equal(0, child.ExitCode);
        Assert.Equal(Value, stdout.Trim());
        Assert.Equal(Value, stderr.Trim());
        Assert.Equal("[redacted]", lease.Redact(stdout).Trim());
        Assert.Equal("[redacted]", lease.Redact(stderr).Trim());
        Assert.Null(Environment.GetEnvironmentVariable(exported));
        lease.Dispose();
        Assert.False(info.Environment.ContainsKey(exported));
    }

    [Fact]
    public async Task RawAndCommonEncodedRepresentationsAreRedactedWithoutHidingOtherText()
    {
        const string value = "example token/é+\"&";
        await Store.SetAsync(Name, value, true, cancellationToken: Ct);
        using var shell = await Store.ShellAsync(Ct);
        var forms = new[]
        {
            value, Uri.EscapeDataString(value), WebUtility.UrlEncode(value), JsonSerializer.Serialize(value)[1..^1],
            Convert.ToBase64String(Encoding.UTF8.GetBytes(value)),
            Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_')
        };
        foreach (string form in forms)
            Assert.Equal("before [redacted] / [redacted] after", shell.Redact($"before {form} / {form} after"));
        Assert.Equal("ordinary output", shell.Redact("ordinary output"));
        Assert.DoesNotContain(value, shell.ToString());
        string view = JsonSerializer.Serialize(shell);
        Assert.Contains(Name, view);
        Assert.DoesNotContain("example", view);
    }

    [Fact]
    public async Task OverlappingMatchesAndTruncationCannotLeaveSecretFragments()
    {
        await Store.SetAsync("ONE", "abccc", true, cancellationToken: Ct);
        await Store.SetAsync("TWO", "cccd", true, cancellationToken: Ct);
        await Store.SetAsync("THREE", "aba", true, cancellationToken: Ct);
        using var shell = await Store.ShellAsync(Ct);
        Assert.Equal("x[redacted]y", shell.Redact("xabcccdy"));
        Assert.Equal("x[redacted]y", shell.Redact("xabababay"));
        Assert.Equal("[redacted]", shell.Redact("truncated abcc", true));
        Assert.Equal("[redacted]", shell.Redact("truncated abcc\n[Output truncated.]"));
        Assert.Equal("[redacted]", shell.Redact("ab\u001b[0mccc"));
        Assert.Equal("[redacted]", shell.Redact(string.Concat(Enumerable.Repeat("aba", 4097))));
        Assert.Equal("[redacted]", shell.Redact(new string('x', 1024 * 1024 + 1)));
    }

    [Fact]
    public async Task PreventsInheritanceUncapturedStreamsOrMultipleLaunches()
    {
        await Store.SetAsync(Name, Value, true, cancellationToken: Ct);
        using var shell = await Store.ShellAsync(Ct);
        var inherited = Prepared();
        inherited.Environment["SYNTHETIC_UNRELATED"] = "other";
        Assert.Throws<InvalidOperationException>(() => shell.ApplyTo(inherited));
        Assert.False(inherited.Environment.ContainsKey(Name));
        var direct = Prepared();
        direct.RedirectStandardError = false;
        Assert.Throws<InvalidOperationException>(() => shell.ApplyTo(direct));
        direct.RedirectStandardError = true;
        direct.UseShellExecute = true;
        Assert.Throws<InvalidOperationException>(() => shell.ApplyTo(direct));
        direct.UseShellExecute = false;
        shell.ApplyTo(direct);
        Assert.Throws<InvalidOperationException>(() => shell.ApplyTo(Prepared()));
        shell.Dispose();
        Assert.Throws<ObjectDisposedException>(() => shell.ApplyTo(Prepared()));
        Assert.Throws<ObjectDisposedException>(() => shell.Redact(Value));
        Assert.Empty(direct.Environment);
    }

    [Fact]
    public async Task ReplacingAValueDoesNotChangeTheRedactorForAnAlreadyRunningChild()
    {
        await Store.SetAsync(Name, Value, true, cancellationToken: Ct);
        using var first = await Store.ShellAsync(Ct);
        await Store.SetAsync(Name, "different sample", cancellationToken: Ct);
        using var second = await Store.ShellAsync(Ct);
        Assert.Equal("[redacted]", first.Redact(Value));
        Assert.Equal("[redacted]", second.Redact("different sample"));
        Assert.True(second.Revision > first.Revision);
        await Store.SelectShellAsync([], cancellationToken: Ct);
        using var third = await Store.ShellAsync(Ct);
        Assert.Empty(third.Names);
        Assert.Equal("normal output", third.Redact("normal output", truncated: true));
    }

    [Fact]
    public async Task ASecretEqualToTheRedactionMarkerCannotBeEchoedByTheReplacement()
    {
        await Store.SetAsync(Name, "[redacted]", true, cancellationToken: Ct);
        using var shell = await Store.ShellAsync(Ct);
        Assert.Empty(shell.Redact("output [redacted]"));
        Assert.Empty(shell.Redact("partial [reda", truncated: true));
        Assert.Equal("normal output", shell.Redact("normal output"));
    }
}
