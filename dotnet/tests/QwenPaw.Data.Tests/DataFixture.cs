using Microsoft.Data.Sqlite;

namespace QwenPaw.Data.Tests;

public abstract class DataFixture : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("qwenpaw_data_");
    protected string Home => _root.FullName;
    protected string Store => Path.Combine(Home, "private");
    protected string Source => Path.Combine(Home, "source.csv");
    protected string Database => Path.Combine(Home, "source.sqlite");
    protected DataWorkspace Workspace { get; }

    protected DataFixture() => Workspace = new DataWorkspace(Store, "analyst");

    protected async Task<DataSetInfo> SalesAsync(string id = "sales")
    {
        await File.WriteAllTextAsync(Source, "day,product,value\n2026-03-01,X,15\n2026-03-01,X,3\n2026-03-02,X,10\n2026-03-01,Y,6\n");
        return await Workspace.ImportCsvAsync(id, Source, "One transaction per row. Values in USD.");
    }

    protected void BuildDatabase(string? sql = null)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql ?? """
            CREATE TABLE regions(id INTEGER PRIMARY KEY, label TEXT NOT NULL);
            CREATE TABLE orders(id INTEGER PRIMARY KEY, region INTEGER REFERENCES regions, price REAL);
            CREATE TABLE hidden(token TEXT);
            INSERT INTO regions VALUES(1,'East'), (2,'West');
            INSERT INTO orders VALUES(1,1,7.5),(2,1,2.50),(3,2,12.5);
            INSERT INTO hidden VALUES('unselected-secret');
            CREATE VIEW not_a_table AS SELECT * FROM hidden;
            CREATE TRIGGER not_copied AFTER INSERT ON orders BEGIN DELETE FROM hidden; END;
            """;
        command.ExecuteNonQuery();
    }

    public void Dispose() => _root.Delete(recursive: true);
}