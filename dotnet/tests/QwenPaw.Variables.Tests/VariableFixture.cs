namespace QwenPaw.Variables.Tests;

public abstract class VariableFixture : IDisposable
{
    protected readonly DirectoryInfo Root = Directory.CreateTempSubdirectory("paw-variables-");
    protected const string Agent = "agent-synthetic-001";
    protected const string Name = "EXAMPLE_TEST_TOKEN";
    protected const string Value = "offline_example_value_19";
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;
    protected static byte[] Key => Enumerable.Range(1, 32).Select(n => (byte)n).ToArray();
    protected string Folder => Path.Combine(Root.FullName, "private");
    protected string StorePath => Assert.Single(Directory.GetFiles(Folder, "*.qpv"));
    protected VariableStore Store { get; }

    protected VariableFixture() => Store = new(Folder, Agent, Key);

    public void Dispose()
    {
        Store.Dispose();
        Root.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }
}
