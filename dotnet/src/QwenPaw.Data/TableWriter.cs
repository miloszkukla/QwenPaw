using System.Text;
using Microsoft.Data.Sqlite;

namespace QwenPaw.Data;

internal sealed record ImportedData(byte[] Image, DataTableInfo[] Tables, DataRelationship[] Relationships);

internal sealed class TableWriter : IDisposable
{
    private readonly DataDatabase _target;
    private readonly SqliteCommand _insert;
    private readonly string _name;
    private readonly DataColumn[] _columns;
    private int _rows;

    internal TableWriter(DataDatabase target, string name, DataColumn[] columns)
    {
        _target = target;
        _name = Limits.Name(name);
        _columns = columns;
        if (columns.Length is 0 or > Limits.Columns ||
            columns.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Length)
            throw new DataAnalysisException(DataFailure.Import, "Choose tables with 1 to 64 distinct column names.");
        _target.Execute(Declaration(name, columns));
        _insert = target.Connection.CreateCommand();
        string[] parameters = Enumerable.Range(0, columns.Length).Select(i => "$p" + i).ToArray();
        _insert.CommandText = $"INSERT INTO {Limits.Quote(name)} VALUES ({string.Join(',', parameters)})";
        foreach (var parameter in parameters)
            _insert.Parameters.AddWithValue(parameter, DBNull.Value);
        _insert.Prepare();
    }

    internal static string Declaration(string name, DataColumn[] columns)
    {
        var declarations = columns.Select(c => Limits.Quote(c.Name) + " " + (c.Type switch
        {
            "INTEGER" or "REAL" or "NUMERIC" or "TEXT" => c.Type,
            _ => ""
        }));
        return "CREATE TABLE " + Limits.Quote(name) + "(" + string.Join(',', declarations) + ")";
    }

    internal void Insert(object?[] row)
    {
        if (++_rows > Limits.Rows || (long)_rows * _columns.Length > Limits.Cells)
            throw new DataAnalysisException(DataFailure.Limit);
        _target.Check();
        ValidateValues(row);
        for (int i = 0; i < row.Length; i++)
            _insert.Parameters[i].Value = row[i] ?? DBNull.Value;
        _insert.ExecuteNonQuery();
    }

    internal static void ValidateValues(object?[] row)
    {
        int bytes = 0;
        for (int i = 0; i < row.Length; i++)
        {
            switch (row[i])
            {
                case string text:
                    int size = Encoding.UTF8.GetByteCount(text);
                    if (text.Contains('\0') || size > Limits.TextBytes || (bytes += size) > 60 * 1024)
                        throw new DataAnalysisException(DataFailure.Limit);
                    break;
                case null or DBNull or long:
                case double number when double.IsFinite(number):
                    break;
                default:
                    throw new DataAnalysisException(DataFailure.Import, "Use only text, finite numbers and nulls in the selected tables.");
            }
        }
    }

    internal DataTableInfo Describe() => new(_name, _rows, _columns);
    public void Dispose() => _insert.Dispose();
}