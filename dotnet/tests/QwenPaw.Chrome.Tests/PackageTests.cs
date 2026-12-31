using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace QwenPaw.Chrome.Tests;

public sealed class PackageTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-chrome-export-");
    private string Output => Path.Combine(_root.FullName, "trusted files");

    [Fact]
    public void ExportPinsExactlyOneOriginAndMinimalLocalExtension()
    {
        var package = ChromePackage.Export(Output, Environment.ProcessPath!);
        var native = JsonElement.Parse(File.ReadAllText(package.ManifestPath));
        Assert.Equal("com.qwenpaw.visible", native.Text("name"));
        Assert.Equal(Path.GetFullPath(Environment.ProcessPath!), native.Text("path"));
        Assert.Equal("stdio", native.Text("type"));
        Assert.Equal(ChromePackage.ExtensionOrigin, Assert.Single(native.Get("allowed_origins").EnumerateArray()).GetString());
        Assert.Equal(["manifest.json", "popup.css", "popup.html", "popup.js"],
            Directory.GetFiles(package.ExtensionDirectory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        var extension = JsonElement.Parse(File.ReadAllText(Path.Combine(package.ExtensionDirectory, "manifest.json")));
        Assert.Equal(3, extension.Number("manifest_version"));
        Assert.Equal("not_allowed", extension.Text("incognito"));
        Assert.Equal(["activeTab", "scripting", "nativeMessaging"],
            extension.Get("permissions").EnumerateArray().Select(p => p.GetString()));
        foreach (var key in new[] { "externally_connectable", "host_permissions", "content_scripts", "background" })
            Assert.False(extension.TryGetProperty(key, out _));

        var digest = SHA256.HashData(Convert.FromBase64String(extension.Text("key")));
        string id = string.Concat(Convert.ToHexString(digest.AsSpan(0, 16))
            .Select(c => (char)('a' + int.Parse(c.ToString(), System.Globalization.NumberStyles.HexNumber))));
        Assert.Equal(ChromePackage.ExtensionId, id);
        Assert.Equal(ChromePackage.ExtensionOrigin, "chrome-extension://" + id + "/");
        string script = File.ReadAllText(Path.Combine(package.ExtensionDirectory, "popup.js"));
        Assert.Contains("connectNative(\"" + ChromePackage.HostName + "\")", script);
        foreach (string forbidden in new[]
        {
            "chrome.debugger", "chrome.cookies", "chrome.storage", "chrome.downloads", "chrome.history",
            "webRequest", "onMessageExternal", "innerHTML", "fetch(", "WebSocket(", "eval(", "new Function("
        })
            Assert.DoesNotContain(forbidden, script);
    }

    [Fact]
    public void ExportNeverOverwritesExistingFilesOrRegistersABrowser()
    {
        var package = ChromePackage.Export(Output, Environment.ProcessPath!);
        File.WriteAllText(package.ManifestPath, "{}");
        Assert.Throws<IOException>(() => ChromePackage.Export(Output, Environment.ProcessPath!));
        Assert.Equal("{}", File.ReadAllText(package.ManifestPath));
        Assert.Equal(2, Directory.EnumerateFileSystemEntries(Output).Count());
    }

    [Fact]
    public void ExportRequiresAbsolutePathsAndAnExistingExecutable()
    {
        Assert.Throws<ArgumentException>(() => ChromePackage.Export("relative", Environment.ProcessPath!));
        Assert.Throws<ArgumentException>(() => ChromePackage.Export(Output, "qwenpaw"));
        Assert.Throws<ArgumentException>(() => ChromePackage.Export(Output, Path.Combine(_root.FullName, "missing")));
        Assert.False(Path.Exists(Output));
    }

    public void Dispose() => _root.Delete(true);
}