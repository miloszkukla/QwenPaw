using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    private string CreateGguf()
    {
        string path = Path.Combine(_root.FullName, "private fixture.gguf");
        using var writer = new BinaryWriter(File.Create(path), Encoding.UTF8);
        void Field(string text)
        {
            writer.Write((long)Encoding.UTF8.GetByteCount(text));
            writer.Write(Encoding.UTF8.GetBytes(text));
        }
        writer.Write("GGUF"u8);
        writer.Write(3);
        writer.Write(1L);
        writer.Write(1L);
        Field("general.architecture");
        writer.Write(8);
        Field("llama");
        Field("a.weight");
        writer.Write(1);
        writer.Write(8L);
        writer.Write(0);
        writer.Write(0L);
        while (writer.BaseStream.Position % 32 != 0) writer.Write((byte)0);
        writer.Write(new byte[32]);
        return path;
    }

    [Fact]
    public async Task LocalLibraryRegistersOnlyAReferenceAndRemembersTheExactSelection()
    {
        var path = CreateGguf();
        var digest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
        var model = await _host.RegisterGgufAsync("fixture", path, digest, token: Token);
        Assert.Equal("gguf-fixture", model.Id);
        Assert.True(model.RegisteredGguf);
        Assert.True(model.TextOnlyTransport);
        Assert.False(_host.Models.IsReadyFor(model));
        Assert.False(_host.Models.IsRunning);
        Assert.False(_host.Models.Installer.IsInstalled);
        Assert.DoesNotContain(_root.FullName, JsonSerializer.Serialize(model));
        Assert.Equal(ModelRouter.Local.Id, _host.CurrentAgent.ProviderId);
        await using var reloaded = new PawHost(_root.FullName, _loop);
        Assert.Equal(model, reloaded.Provider(model.Id));
        var entry = Assert.Single(reloaded.Models.Library.List());
        Assert.Equal(digest, entry.Sha256);
        Assert.Equal(path, entry.ModelPath);
        Assert.Equal(model, ModelRouter.GgufProfile(entry));
        Assert.Equal("fixture", Assert.Single(await reloaded.Models.ListModelsAsync(model, Token)));
        Assert.Throws<ArgumentException>(() => _host.SaveProvider(model));
        Assert.Throws<ArgumentException>(() => _host.SaveProvider(model with { BaseUrl = "https://example.invalid" }));
        Assert.Throws<ArgumentException>(() => GenerationParameters.Apply(model, """{"max_tokens":500}"""));
        Assert.Throws<ArgumentException>(() => _host.SaveAgent(_host.CurrentAgent with { FallbackProviderId = model.Id }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.Models.ResolveAsync(model, Token));
        var changed = await File.ReadAllBytesAsync(path, Token);
        changed[^1] = 77;
        await File.WriteAllBytesAsync(path, changed, Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => reloaded.Models.Library.ValidateAsync(entry.Alias,
            cancellationToken: Token));
        await reloaded.ForgetGgufAsync("fixture", entry.Revision, Token);
        Assert.Empty(_host.Models.Library.List());
        Assert.Throws<KeyNotFoundException>(() => _host.Provider(model.Id));
        Assert.Equal(changed, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task LocalLibraryRequiresALiveRevisionAndRefusesRemovalWhileInUse()
    {
        var path = CreateGguf();
        var provider = await _host.RegisterGgufAsync("demo", path, token: Token);
        var original = _host.Models.Library.Get("demo");
        await _host.ForgetGgufAsync("demo", original.Revision, Token);
        var current = await _host.RegisterGgufAsync("demo", path, token: Token);
        var revision = _host.Models.Library.Get("demo").Revision;
        Assert.NotEqual(original.Revision, revision);
        Assert.NotEqual(provider.BaseUrl, current.BaseUrl);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.ForgetGgufAsync("demo", original.Revision, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.CheckModelAsync("default", provider, cancellationToken: Token));
        using (WorkspaceLease.Acquire(_root.FullName, "gguf:demo"))
            await Assert.ThrowsAsync<InvalidOperationException>(() => _host.ForgetGgufAsync("demo", revision, Token));
        _host.SaveAgent(_host.CurrentAgent with { ProviderId = current.Id });
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.ForgetGgufAsync("demo", revision, Token));
        _host.SaveAgent(_host.CurrentAgent with { ProviderId = "codex" });
        var chat = _host.CreateChat("default", providerId: current.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.ForgetGgufAsync("demo", revision, Token));
        await _host.DeleteConversationAsync(chat.Id);
        await _host.ForgetGgufAsync("demo", revision, Token);
        Assert.True(File.Exists(path));
        Assert.Empty(_host.Models.Library.List());
    }

    [Fact]
    public async Task LocalLibraryRestoresOnlyWithTheSameModelFile()
    {
        var path = CreateGguf();
        var original = File.ReadAllBytes(path);
        var profile = await _host.RegisterGgufAsync("restore", path, token: Token);
        _host.SaveAgent(_host.CurrentAgent with { ProviderId = profile.Id });
        Assert.True(_host.Models.Library.Forget("restore"));
        var changed = original.ToArray();
        changed[^1] = 9;
        await File.WriteAllBytesAsync(path, changed, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.RegisterGgufAsync("restore", path, token: Token));
        Assert.Empty(_host.Models.Library.List());
        Assert.Equal(profile, _host.Provider(profile.Id));
        await File.WriteAllBytesAsync(path, original, Token);
        var restored = await _host.RegisterGgufAsync("restore", path, token: Token);
        Assert.Equal(profile.Id, restored.Id);
        Assert.Equal(_host.CurrentAgent.ProviderId, restored.Id);
        Assert.NotEqual(profile.BaseUrl, restored.BaseUrl);
    }

    [Fact]
    public async Task LocalLibraryRejectsWrongDigestsAndConflictingHttpIdsWithoutChangingEitherStore()
    {
        string path = CreateGguf();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _host.RegisterGgufAsync("bad", path, new string('0', 64), token: Token));
        Assert.Throws<KeyNotFoundException>(() => _host.Provider("gguf-bad"));
        var http = new ProviderProfile("gguf-mine", "Existing", ProviderKind.OpenAI, "https://example.invalid", "chat");
        _host.Store.SaveProvider(http);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.RegisterGgufAsync("mine", path, token: Token));
        Assert.Empty(_host.Models.Library.List());
        Assert.Equal(http, _host.Provider(http.Id));
    }
}
