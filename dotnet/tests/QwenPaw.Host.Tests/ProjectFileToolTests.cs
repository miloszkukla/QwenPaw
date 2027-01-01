using System.Text;
using System.Text.Json;
using QwenPaw.Coding;
using QwenPaw.Core;
using QwenPaw.Runtime;
using Xunit;

namespace QwenPaw.Host.Tests;

public sealed class ProjectFileToolTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw project tools ");
    private readonly GitProject _project;
    private readonly ProjectFileTools _tools;
    private bool _current = true;
    private const string Secret = "PRIVATE_FIXTURE_SECRET";
    private const string Target = "alpha.cs";

    public ProjectFileToolTests()
    {
        _project = new GitProject(_root.FullName);
        _tools = new ProjectFileTools(_project, () => _current);
    }

    private string Local(string path = Target) => Path.Combine(_root.FullName, path);
    public void Dispose() => _root.Delete(recursive: true);
    private ToolBinding Binding(string name, ProjectFileTools? tools = null) =>
        (tools ?? _tools).Bindings.Single(b => b.Definition.Name == name);
    private static ToolCall Call(string name, object args) => new(Guid.NewGuid().ToString("N"), name, JsonSerializer.Serialize(args));

    private async Task<ChatMessage> Invoke(ToolCall call, bool error = false, ProjectFileTools? tools = null)
    {
        var binding = Binding(call.Name, tools);
        var review = binding.Review!(call);
        Assert.False(review.Blocked, review.Message);
        Assert.Equal(review, binding.Review(call));
        var result = await binding.Execute(call, Token);
        Assert.Equal(error, result.IsError);
        Assert.Equal(Role.Tool, result.Role);
        Assert.Equal(call.Id, result.ToolCallId);
        Assert.Equal(call.Name, result.ToolName);
        Assert.DoesNotContain(_root.FullName, result.Text);
        Assert.DoesNotContain(Secret, result.Text);
        Assert.InRange(result.Text.Length, 1, 48000);
        return result;
    }

    private async Task<JsonElement> Run(string name, object args) =>
        JsonElement.Parse((await Invoke(Call(name, args))).Text);

    private async Task<string> Snapshot(string path = Target) =>
        (await Run("project_read", new { path })).GetProperty("snapshot").GetString()!;

    private async Task Denied(ToolCall call, ProjectFileTools? tools = null, string? bindingName = null)
    {
        var binding = Binding(bindingName ?? call.Name, tools);
        var review = binding.Review!(call);
        Assert.True(review.Blocked);
        Assert.DoesNotContain(Secret, review.Message);
        var result = await binding.Execute(call, Token);
        Assert.True(result.IsError);
        Assert.DoesNotContain(Secret, result.Text);
        Assert.DoesNotContain(_root.FullName, result.Text);
    }

    [Fact]
    public void FourScopedBindingsAlwaysAskForApprovalAndNeverOffload()
    {
        Assert.Equal(new[] { "project_list", "project_read", "project_replace", "project_create" },
            _tools.Bindings.Select(b => b.Definition.Name));
        Assert.All(_tools.Bindings, binding =>
        {
            Assert.True(binding.Definition.RequiresApproval);
            Assert.Null(binding.OffloadTimeout);
            Assert.False(binding.Delegates);
            Assert.NotNull(binding.Review);
            var schema = JsonElement.Parse(binding.Definition.Schema);
            Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
            Assert.Equal("object", schema.GetProperty("type").GetString());
            Assert.Contains("path", schema.GetProperty("required").EnumerateArray().Select(p => p.GetString()));
            Assert.DoesNotContain(_root.FullName, binding.Definition.Description + binding.Definition.Schema);
        });
    }

    [Fact]
    public async Task ReviewingAReadDoesNotProbeTheFileOrCaptureAnyContents()
    {
        var read = Call("project_read", new { path = Target, start_line = 2, end_line = 2 });
        var review = Binding(read.Name).Review!;
        var before = review(read);
        Assert.False(before.Blocked);
        Assert.Contains(JsonSerializer.Serialize(_project.Root), before.Message);
        Assert.Contains(Target, before.Message);
        Assert.Contains("2–2", before.Message);
        Assert.Contains("durable chat history", before.Message);
        Assert.Empty(_root.EnumerateFileSystemInfos());
        await File.WriteAllTextAsync(Local(), "first\nsecond\nthird\n", Token);
        Assert.Equal(before, review(read));
        var result = JsonElement.Parse((await Invoke(read)).Text);
        Assert.Equal("second\n", result.GetProperty("text").GetString());
        Assert.Equal(2, result.GetProperty("start_line").GetInt32());
        Assert.Equal(2, result.GetProperty("end_line").GetInt32());
        Assert.True(result.GetProperty("truncated").GetBoolean());
        Assert.Equal(3, result.GetProperty("next_start_line").GetInt32());
        Assert.Matches("^[a-f0-9]{32}$", result.GetProperty("snapshot").GetString());
    }

    [Theory]
    [InlineData("project_list", "{}")]
    [InlineData("project_list", "[]")]
    [InlineData("project_list", "{\"Path\":\"\"}")]
    [InlineData("project_list", "{\"path\":\"\",\"recursive\":true}")]
    [InlineData("project_list", "{\"path\":\"\",\"path\":\"other\"}")]
    [InlineData("project_read", "{\"path\":\"\"}")]
    [InlineData("project_read", "{\"path\":null}")]
    [InlineData("project_read", "{\"path\":1}")]
    [InlineData("project_read", "{\"path\":\"a\",\"start_line\":0}")]
    [InlineData("project_read", "{\"path\":\"a\",\"start_line\":1.0}")]
    [InlineData("project_read", "{\"path\":\"a\",\"end_line\":\"2\"}")]
    [InlineData("project_read", "{\"path\":\"a\",\"end_line\":null}")]
    [InlineData("project_read", "{\"path\":\"a\",\"end_line\":201}")]
    [InlineData("project_read", "{\"path\":\"a\",\"start_line\":2,\"end_line\":1}")]
    [InlineData("project_read", "{\"path\":\"a\",\"start_line\":1048577}")]
    [InlineData("project_read", "{\"path\":\"a\",\"Start_Line\":1}")]
    [InlineData("project_read", "{\"path\":\"a\",\"file_path\":\"b\"}")]
    [InlineData("project_read", "{\"path\":\"a\",\"start_line\":1,\"start_line\":2}")]
    [InlineData("project_create", "{\"path\":\"a\"}")]
    [InlineData("project_create", "{\"path\":\"a\",\"text\":null}")]
    [InlineData("project_create", "{\"path\":\"a\",\"text\":\"x\",\"overwrite\":false}")]
    [InlineData("project_create", "{\"path\":\"a\",\"text\":\"\\uD800\"}")]
    [InlineData("project_create", "{\"path\":\"a\",\"text\":\"x\\u0000\"}")]
    [InlineData("project_create", "{\"path\":\"a\",\"text\":\"x\\r\\n\"}")]
    [InlineData("project_create", "{\"path\":\"a\",\"text\":{}}")]
    [InlineData("project_replace", "{\"path\":\"a\",\"old_text\":\"x\",\"new_text\":\"y\"}")]
    [InlineData("project_replace", "{\"path\":\"a\",\"snapshot\":\"no\",\"old_text\":\"x\",\"new_text\":\"y\"}")]
    [InlineData("project_replace", "malformed")]
    public async Task NonCanonicalOrOutOfRangeArgumentsAreDeniedBeforeAnyFileOperation(string name, string json)
    {
        await Denied(new("test", name, json));
        Assert.Empty(_root.EnumerateFileSystemInfos());
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("dir/../outside")]
    [InlineData("dir//file")]
    [InlineData("/rooted")]
    [InlineData("C:/absolute")]
    [InlineData("dir\\sub")]
    [InlineData("dir/./file")]
    [InlineData(".git/config")]
    [InlineData("src/.qwenpaw/config")]
    [InlineData("customer.env.prod")]
    [InlineData("credentials.json.bak")]
    [InlineData("id_rsa.pub")]
    [InlineData("NUL.txt")]
    [InlineData("name.txt:alternate")]
    [InlineData(".ssh/authorized_keys")]
    [InlineData("AppData/sub")]
    [InlineData("Application Support/file")]
    [InlineData("Keychains/abc")]
    [InlineData("filename ")]
    [InlineData("parent/private.key")]
    [InlineData("file?.cs")]
    [InlineData("a\u202eb.txt")]
    [InlineData("safe\nfake")]
    [InlineData("token=" + Secret)]
    public async Task UnsafePathsFailInReviewAndExecution(string path)
    {
        await Denied(Call("project_list", new { path }));
        await Denied(Call("project_read", new { path }));
        await Denied(Call("project_create", new { path, text = "draft" }));
        Assert.Empty(_root.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task WrongToolOversizedAndMissingInputsCannotBypassValidation()
    {
        var call = Call("project_read", new { path = Target });
        await Denied(call, bindingName: "project_list");
        await Denied(call with { Id = "" });
        await Denied(call with { Arguments = call.Arguments + new string(' ', 54000) });
        await Denied(Call("project_read", new { path = new string('a', 256) }));
        await Denied(Call("project_read", new { path = string.Join('/', Enumerable.Repeat("a", 65)) }));
        await Denied(Call("project_create", new { path = Target, text = new string('x', 4097) }));
        Assert.Empty(_root.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task OriginalEncodingEndingsAndUndisclosedDuplicatesSurviveTheEdit()
    {
        await File.WriteAllTextAsync(Local(), "target\r\nleft target right\r\ntarget\r\n", Encoding.Unicode, Token);
        var slice = await Run("project_read", new { path = Target, start_line = 2, end_line = 2 });
        var snapshot = slice.GetProperty("snapshot").GetString();
        var replace = Call("project_replace", new { path = Target, snapshot, old_text = "target", new_text = "Δ\nnext" });
        var review = Binding(replace.Name).Review!(replace);
        Assert.Contains("2–2", review.Message);
        Assert.Contains("\nold_text = \"target\"", review.Message);
        Assert.Contains("\nnew_text = \"Δ\\nnext\"", review.Message);
        Assert.DoesNotContain("left", review.Message);
        var result = JsonElement.Parse((await Invoke(replace)).Text);
        Assert.Equal("replaced", result.GetProperty("action").GetString());
        Assert.False(result.TryGetProperty("snapshot", out _));
        var expected = Encoding.Unicode.GetPreamble().Concat(
            Encoding.Unicode.GetBytes("target\r\nleft Δ\r\nnext right\r\ntarget\r\n")).ToArray();
        Assert.Equal(expected, await File.ReadAllBytesAsync(Local(), Token));
        Assert.Equal(expected.Length, result.GetProperty("size").GetInt32());
        await Denied(replace);
    }

    [Fact]
    public async Task OnlyAnExactUniqueMatchInsideTheDisclosedRangeMayChange()
    {
        const string original = "undisclosed\nxxx y y Ω\nend";
        await File.WriteAllTextAsync(Local(), original, Token);
        string? snapshot = (await Run("project_read", new { path = Target, start_line = 2, end_line = 2 }))
            .GetProperty("snapshot").GetString();
        foreach (var old in new[] { "undisclosed", "end", "xxx y y Ω\nend", "xx", "y", "XXX", "", new string('a', 4097) })
            await Denied(Call("project_replace", new { path = Target, snapshot, old_text = old, new_text = "change" }));
        foreach (var next in new[] { "Ω", "\r", "\0", "\u202e", new string('a', 4097) })
            await Denied(Call("project_replace", new { path = Target, snapshot, old_text = "Ω", new_text = next }));
        Assert.Equal(original, await File.ReadAllTextAsync(Local(), Token));
        await Run("project_replace", new { path = Target, snapshot, old_text = " Ω", new_text = "" });
        Assert.Equal("undisclosed\nxxx y y\nend", await File.ReadAllTextAsync(Local(), Token));
    }

    [Fact]
    public async Task SnapshotsAreBoundToOnePathAndOneTurnWithBoundedRetention()
    {
        await File.WriteAllTextAsync(Local(), "old", Token);
        await File.WriteAllTextAsync(Local("second"), "old", Token);
        string first = await Snapshot();
        ToolCall Edit(string path, string snapshot) =>
            Call("project_replace", new { path, snapshot, old_text = "old", new_text = "new" });
        await Denied(Edit("second", first));
        await Denied(Edit(Target, first), new ProjectFileTools(_project, () => true));
        await Denied(Edit(Target, new string('0', 32)));
        var ids = new HashSet<string> { first };
        for (int i = 0; i < 3; i++) Assert.True(ids.Add(await Snapshot()));
        Assert.False(Binding("project_replace").Review!(Edit(Target, first)).Blocked);
        string latest = await Snapshot();
        await Denied(Edit(Target, first));
        await Invoke(Edit(Target, latest));
        foreach (string id in ids) await Denied(Edit(Target, id));
        Assert.Equal("old", await File.ReadAllTextAsync(Local("second"), Token));
    }

    [Fact]
    public async Task AChangeOutsideTheSelectedRangeInvalidatesTheOriginalSnapshotWithoutReopening()
    {
        const string original = "line\noriginal\n";
        await File.WriteAllTextAsync(Local(), original, Token);
        var slice = await Run("project_read", new { path = Target, end_line = 1 });
        string? snapshot = slice.GetProperty("snapshot").GetString();
        var change = Call("project_replace", new { path = Target, snapshot, old_text = "line", new_text = "edited" });
        Assert.False(Binding(change.Name).Review!(change).Blocked);
        await File.WriteAllTextAsync(Local(), "line\nexternal\n", Token);
        var result = await Invoke(change, error: true);
        Assert.Contains("new read", result.Text);
        Assert.Equal("line\nexternal\n", await File.ReadAllTextAsync(Local(), Token));
        await File.WriteAllTextAsync(Local(), original, Token);
        await Denied(change);
    }

    [Fact]
    public async Task CredentialChecksCoverWholeFilesArgumentsAndAssembledReplacements()
    {
        string credential = "password=" + Secret;
        await File.WriteAllTextAsync(Local(), "ordinary\n" + credential, Token);
        var denied = await Invoke(Call("project_read", new { path = Target, end_line = 1 }), error: true);
        Assert.DoesNotContain("ordinary", denied.Text);
        Assert.DoesNotContain("snapshot", denied.Text);
        await Denied(Call("project_create", new { path = "another", text = credential }));
        const string source = "password=short";
        await File.WriteAllTextAsync(Local(), source, Token);
        var snapshot = await Snapshot();
        foreach (var next in new[] { credential, Secret })
            await Denied(Call("project_replace", new { path = Target, snapshot, old_text = "short", new_text = next }));
        Assert.Equal(source, await File.ReadAllTextAsync(Local(), Token));
        Assert.False(File.Exists(Local("another")));
    }

    [Fact]
    public async Task CreateIsUtf8OnlyInAnExistingDirectoryAndCannotOverwrite()
    {
        Directory.CreateDirectory(Local("src"));
        var create = Call("project_create", new { path = "src/new.cs", text = "こんにちは\n" });
        var review = Binding(create.Name).Review!(create);
        Assert.Contains("こんにちは", review.Message);
        Assert.False(File.Exists(Local("src/new.cs")));
        var result = JsonElement.Parse((await Invoke(create)).Text);
        Assert.Equal("created", result.GetProperty("action").GetString());
        Assert.Equal("src/new.cs", result.GetProperty("path").GetString());
        Assert.False(result.TryGetProperty("snapshot", out _));
        await Invoke(Call("project_create", new { path = "src/new.cs", text = "overwrite" }), error: true);
        Assert.Equal("こんにちは\n"u8.ToArray(), await File.ReadAllBytesAsync(Local("src/new.cs"), Token));
        await Invoke(Call("project_create", new { path = "absent/new", text = "" }), error: true);
        Assert.False(Directory.Exists(Local("absent")));
    }

    [Fact]
    public async Task GrantsAndCancellationAreRecheckedAcrossEveryBinding()
    {
        await File.WriteAllTextAsync(Local(), "old", Token);
        var snapshot = await Snapshot();
        ToolCall[] calls =
        [
            Call("project_list", new { path = "" }),
            Call("project_read", new { path = Target }),
            Call("project_replace", new { path = Target, snapshot, old_text = "old", new_text = "edited" }),
            Call("project_create", new { path = "another", text = "draft" })
        ];
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        lifetime.Cancel();
        foreach (var call in calls)
        {
            _current = true;
            var binding = Binding(call.Name);
            Assert.False(binding.Review!(call).Blocked);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => binding.Execute(call, lifetime.Token));
            _current = false;
            await Denied(call);
        }
        Assert.Equal("old", await File.ReadAllTextAsync(Local(), Token));
        Assert.False(File.Exists(Local("another")));
    }

    [Theory]
    [InlineData("project_list")]
    [InlineData("project_read")]
    [InlineData("project_create")]
    public async Task LosingTheGrantDuringExecutionDisclosesNothingAndBlocksCreation(string name)
    {
        await File.WriteAllTextAsync(Local(), "SENSITIVE_VALUE", Token);
        int checks = 0;
        var tools = new ProjectFileTools(_project, () => ++checks == 1);
        var call = name switch
        {
            "project_list" => Call(name, new { path = "" }),
            "project_read" => Call(name, new { path = Target }),
            _ => Call(name, new { path = "another", text = "draft" })
        };
        var result = await Binding(name, tools).Execute(call, Token);
        Assert.True(result.IsError);
        Assert.DoesNotContain("SENSITIVE_VALUE", result.Text);
        Assert.DoesNotContain(Target, result.Text);
        Assert.False(File.Exists(Local("another")));
        await Denied(call, new ProjectFileTools(_project, () => throw new IOException(Secret)));
    }

    [Fact]
    public async Task ListingIsBoundedAndDisclosesOnlySafeNamesAtTheRequestedLevel()
    {
        Directory.CreateDirectory(Local("src"));
        await File.WriteAllTextAsync(Local("src/inside"), Secret, Token);
        foreach (var hidden in new[] { ".editor", "client.env", "token=" + Secret, "credentials.json" })
            await File.WriteAllTextAsync(Local(hidden), Secret, Token);
        await File.WriteAllTextAsync(Local(), "ordinary", Token);
        var listing = await Run("project_list", new { path = "." });
        Assert.Equal("", listing.GetProperty("path").GetString());
        var entries = listing.GetProperty("entries");
        Assert.Equal(2, entries.GetArrayLength());
        Assert.Equal("src", entries[0].GetProperty("name").GetString());
        Assert.True(entries[0].GetProperty("directory").GetBoolean());
        Assert.Equal(Target, entries[1].GetProperty("name").GetString());
        Assert.Equal(8, entries[1].GetProperty("size").GetInt64());
        Assert.False(listing.GetProperty("truncated").GetBoolean());
        for (int i = 0; i < 130; i++) await File.WriteAllTextAsync(Local($"src/{i}.cs"), "", Token);
        var large = await Run("project_list", new { path = "src" });
        Assert.Equal(128, large.GetProperty("entries").GetArrayLength());
        Assert.True(large.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task ReadPaginationPreservesCompleteLinesAndPassesThroughNoLongOrBinaryData()
    {
        await File.WriteAllTextAsync(Local(), string.Concat(Enumerable.Repeat("line\n", 200)) + "last", Token);
        var first = await Run("project_read", new { path = Target });
        Assert.Equal(200, first.GetProperty("end_line").GetInt32());
        Assert.Equal(201, first.GetProperty("next_start_line").GetInt32());
        var final = await Run("project_read", new { path = Target, start_line = 201 });
        Assert.Equal("last", final.GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, final.GetProperty("next_start_line").ValueKind);
        Assert.False(final.GetProperty("truncated").GetBoolean());
        await Invoke(Call("project_read", new { path = Target, start_line = 202 }), error: true);
        string line = new string('a', 5999) + "\n";
        await File.WriteAllTextAsync(Local(), line + new string('a', 6001), Token);
        var limited = await Run("project_read", new { path = Target });
        Assert.Equal(line, limited.GetProperty("text").GetString());
        Assert.Equal(2, limited.GetProperty("next_start_line").GetInt32());
        await Invoke(Call("project_read", new { path = Target, start_line = 2 }), error: true);
        foreach (var raw in new[] { "prefix\n\0", "prefix\n" + new string('a', GitProject.MaximumTextBytes) })
        {
            await File.WriteAllTextAsync(Local(), raw, Token);
            var result = await Invoke(Call("project_read", new { path = Target, end_line = 1 }), error: true);
            Assert.DoesNotContain("prefix", result.Text);
        }
        await File.WriteAllTextAsync(Local(), "", Token);
        var empty = await Run("project_read", new { path = Target });
        Assert.Equal("", empty.GetProperty("text").GetString());
    }

    [Fact]
    public async Task EditsCheckTheEncodedByteLimitBeforeApproval()
    {
        string source = "x\n" + new string('a', GitProject.MaximumTextBytes - 2);
        await File.WriteAllTextAsync(Local(), source, Token);
        string snapshot = (await Run("project_read", new { path = Target, end_line = 1 })).GetProperty("snapshot").GetString()!;
        await Denied(Call("project_replace", new { path = Target, snapshot, old_text = "x", new_text = "Δ" }));
        Assert.Equal(source, await File.ReadAllTextAsync(Local(), Token));
    }

    [Fact]
    public async Task SymlinksAndNestedProjectMarkersStayOutsideTheEditor()
    {
        Directory.CreateDirectory(Local("nested/.git"));
        await File.WriteAllTextAsync(Local("nested/file"), Secret, Token);
        await Invoke(Call("project_read", new { path = "nested/file" }), error: true);
        await Invoke(Call("project_create", new { path = "nested/file2", text = "value" }), error: true);
        Assert.False(File.Exists(Local("nested/file2")));
        if (OperatingSystem.IsWindows()) return;
        await File.WriteAllTextAsync(Local(), "old", Token);
        string snapshot = await Snapshot();
        File.Delete(Local());
        File.CreateSymbolicLink(Local(), Local("nested/file"));
        await Invoke(Call("project_read", new { path = Target }), error: true);
        await Invoke(Call("project_replace", new { path = Target, snapshot, old_text = "old", new_text = "new" }), error: true);
        Assert.Equal(Secret, await File.ReadAllTextAsync(Local("nested/file"), Token));
    }
}
