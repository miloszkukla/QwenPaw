using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace QwenPaw.Package;

internal static class Notices
{
    // Use the two actual release dependency manifests. Do not copy test dependencies or build tools.
    public static void Write(string source, string artifacts, string binary, string bundle)
    {
        string output = Directory.CreateDirectory(Path.Combine(bundle, "notices")).FullName;
        var packages = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var manifest in Directory.GetFiles(binary, "*.deps.json"))
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(manifest));
            foreach (var item in json.RootElement.GetProperty("libraries").EnumerateObject())
            {
                if (item.Value.GetProperty("type").GetString() == "project") continue;
                packages.Add(item.Name.StartsWith("runtimepack.", StringComparison.Ordinal) ? item.Name[12..] : item.Name);
            }
        }

        string assets = Directory.EnumerateFiles(artifacts, "project.assets.json", SearchOption.AllDirectories).First();
        using var project = JsonDocument.Parse(File.ReadAllBytes(assets));
        var folders = project.RootElement.GetProperty("packageFolders").EnumerateObject().Select(f => f.Name).ToArray();
        var report = new StringBuilder("""
            # Third-party components

            The root LICENSE contains the Apache 2.0 terms. The notices directory includes the license files distributed with the packages, the Visual Compact font licenses, the Inter typeface and Lucide icon notices, and the BSD terms for Markdig. For components listed as MIT, see the MIT terms below. The package metadata identifies the respective authors or copyright holders.

            | Component | License | Attribution |
            | --- | --- | --- |
            """).AppendLine();
        foreach (string package in packages)
        {
            string id = package.Split('/')[0];
            string dir = folders.Select(f => Path.Combine(f, package.ToLowerInvariant())).FirstOrDefault(Directory.Exists)
                ?? throw new InvalidDataException($"Missing NuGet metadata for {package}.");
            var metadata = XDocument.Load(Directory.GetFiles(dir, "*.nuspec").Single()).Root!.Elements().Single(e => e.Name.LocalName == "metadata");
            string? Field(string key) => metadata.Elements().FirstOrDefault(e => e.Name.LocalName == key)?.Value;
            string author = Field("copyright") ?? Field("authors") ?? "";
            report.AppendLine($"| [{package}](https://www.nuget.org/packages/{package}) | {Field("license")} | {author.Replace("|", "\\|")} |");
            foreach (var file in Directory.GetFiles(dir))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (name.Equals("license", StringComparison.OrdinalIgnoreCase) || name.Contains("notice", StringComparison.OrdinalIgnoreCase))
                    File.Copy(file, Path.Combine(output, $"{id}-{name}.md"));
            }
        }

        string fonts = Path.Combine(source, "..", "src", "qwenpaw", "agents", "context", "visual_compression", "assets");
        foreach (var file in Directory.GetFiles(fonts, "*_LICENSE.txt"))
            File.Copy(file, Path.Combine(output, Path.GetFileNameWithoutExtension(file) + ".md"));
        foreach (var file in Directory.GetFiles(Path.Combine(source, "tools", "QwenPaw.Package", "Notices"), "*.md"))
            File.Copy(file, Path.Combine(output, Path.GetFileName(file)));

        string mit = File.ReadAllText(Directory.GetFiles(output, "Microsoft.NETCore.App.Runtime.*-LICENSE.md").Single());
        int terms = mit.IndexOf("Permission is hereby granted", StringComparison.Ordinal);
        if (terms == -1) throw new InvalidDataException("Unable to find the runtime MIT terms.");
        report.AppendLine().AppendLine("## MIT terms").AppendLine().AppendLine(mit[terms..]);
        File.WriteAllText(Path.Combine(bundle, "ThirdParty.md"), report.ToString());
    }
}
