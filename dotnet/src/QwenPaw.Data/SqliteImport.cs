namespace QwenPaw.Data;

internal static class SqliteImport
{
    internal static string[] Available(DataDatabase source)
    {
        using var command = source.Connection.CreateCommand();
        command.CommandText = "PRAGMA main.table_list;";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
        {
            source.Check();
            string name = reader.GetString(1);
            if (reader.GetString(0) != "main" || reader.GetString(2) != "table" ||
                name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase))
                continue;
            if (names.Count >= 512)
                throw new DataAnalysisException(DataFailure.Limit);
            names.Add(Limits.Name(name));
        }
        return names.Order(StringComparer.Ordinal).ToArray();
    }

    internal static ImportedData Read(byte[] input, string[] selected, CancellationToken token)
    {
        if (selected.Length is 0 or > Limits.Tables ||
            selected.Distinct(StringComparer.OrdinalIgnoreCase).Count() != selected.Length)
            throw new DataAnalysisException(DataFailure.InvalidRequest, "Select 1 to 16 different SQLite tables.");
        using var source = new DataDatabase(input, false, token);
        var available = Available(source);
        if (selected.Any(name => !available.Contains(name, StringComparer.Ordinal)))
            throw new DataAnalysisException(DataFailure.Import, "Choose exact ordinary table names from the SQLite source.");
        using var target = new DataDatabase(null, false, token);
        target.Execute("BEGIN;");
        var tables = new List<DataTableInfo>();
        int rows = 0, cells = 0;
        foreach (var name in selected)
        {
            var columns = Columns(source, name);
            using var table = new TableWriter(target, name, columns);
            using var command = source.Connection.CreateCommand();
            command.CommandText = "SELECT " + string.Join(',', columns.Select(c => Limits.Quote(c.Name))) +
                " FROM main." + Limits.Quote(name);
            using var reader = command.ExecuteReader();
            var values = new object[columns.Length];
            while (reader.Read())
            {
                source.Check();
                if (++rows > Limits.Rows || (cells += columns.Length) > Limits.Cells)
                    throw new DataAnalysisException(DataFailure.Limit);
                reader.GetValues(values);
                table.Insert(values);
            }
            tables.Add(table.Describe());
        }
        var relationships = Relationships(source, tables);
        foreach (var table in tables)
        {
            var key = table.Columns.Where(c => c.PrimaryKey > 0).OrderBy(c => c.PrimaryKey).Select(c => c.Name).ToArray();
            if (key.Length > 0)
                AddIndex(target, table.Name, key);
        }
        foreach (var link in relationships)
            AddIndex(target, link.Table, link.Columns);
        target.Execute("COMMIT;");
        return new(target.Snapshot(), tables.ToArray(), relationships);
    }

    private static void AddIndex(DataDatabase target, string table, string[] columns)
    {
        string names = string.Join(',', columns.Select(Limits.Quote));
        target.Execute($"CREATE INDEX idx_{Guid.NewGuid():N} ON {Limits.Quote(table)}({names});");
    }

    private static DataColumn[] Columns(DataDatabase source, string table)
    {
        using var command = source.Connection.CreateCommand();
        command.CommandText = $"PRAGMA main.table_xinfo({Limits.Quote(table)});";
        using var reader = command.ExecuteReader();
        var columns = new List<DataColumn>();
        while (reader.Read())
        {
            if (reader.GetInt32(6) != 0)
                throw new DataAnalysisException(DataFailure.Import, "Select ordinary tables without hidden or generated columns.");
            string declaration = reader.GetString(2).ToUpperInvariant();
            string type = declaration switch
            {
                _ when declaration.Contains("INT") => "INTEGER",
                _ when declaration.Contains("TEXT") || declaration.Contains("CHAR") || declaration.Contains("CLOB") => "TEXT",
                _ when declaration.Length == 0 || declaration.Contains("BLOB") => "MIXED",
                _ when declaration.Contains("REAL") || declaration.Contains("FLOA") || declaration.Contains("DOUB") => "REAL",
                _ => "NUMERIC"
            };
            columns.Add(new(Limits.Name(reader.GetString(1)), type, !reader.GetBoolean(3), reader.GetInt32(5)));
        }
        return columns.ToArray();
    }

    private static DataRelationship[] Relationships(DataDatabase source, List<DataTableInfo> selected)
    {
        var links = new List<DataRelationship>();
        foreach (var table in selected)
        {
            using var command = source.Connection.CreateCommand();
            command.CommandText = $"PRAGMA main.foreign_key_list({Limits.Quote(table.Name)});";
            using var reader = command.ExecuteReader();
            var pairs = new List<(int Key, int Position, string Parent, string From, string To)>();
            while (reader.Read())
            {
                source.Check();
                var other = selected.Find(item => item.Name.Equals(reader.GetString(2), StringComparison.OrdinalIgnoreCase));
                if (other == null)
                    continue;
                int position = reader.GetInt32(1);
                var from = table.Columns.FirstOrDefault(c => c.Name.Equals(reader.GetString(3), StringComparison.OrdinalIgnoreCase));
                var to = reader.IsDBNull(4)
                    ? other.Columns.FirstOrDefault(c => c.PrimaryKey == position + 1)
                    : other.Columns.FirstOrDefault(c => c.Name.Equals(reader.GetString(4), StringComparison.OrdinalIgnoreCase));
                if (from == null || to == null || pairs.Count >= 128)
                    throw new DataAnalysisException(DataFailure.Import);
                pairs.Add((reader.GetInt32(0), position, other.Name, from.Name, to.Name));
            }
            foreach (var group in pairs.GroupBy(pair => pair.Key))
            {
                var ordered = group.OrderBy(pair => pair.Position).ToArray();
                links.Add(new(table.Name, ordered.Select(pair => pair.From).ToArray(), ordered[0].Parent,
                    ordered.Select(pair => pair.To).ToArray()));
                if (links.Count > 64)
                    throw new DataAnalysisException(DataFailure.Limit);
            }
        }
        return links.ToArray();
    }
}