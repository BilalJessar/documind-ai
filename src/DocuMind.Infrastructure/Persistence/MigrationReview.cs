using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace DocuMind.Infrastructure.Persistence;

public static class MigrationReview
{
    // Inspect the compiled Up operations without opening a database connection.
    // The currently deployed application must still run after a rollback.
    public static bool CanDeploy(IMigrationsAssembly assembly, string[] applied)
    {
        var migrations = assembly.Migrations.OrderBy(m => m.Key, StringComparer.Ordinal).ToArray();
        if (applied.Length == 0 || applied.Length >= migrations.Length ||
            !migrations.Take(applied.Length).Select(m => m.Key).SequenceEqual(applied)) return false;
        return IsAdditive(migrations.Skip(applied.Length).SelectMany(m =>
            assembly.CreateMigration(m.Value, "Npgsql.EntityFrameworkCore.PostgreSQL").UpOperations));
    }

    public static bool IsAdditive(IEnumerable<MigrationOperation> operations)
    {
        var newTables = new HashSet<string>(StringComparer.Ordinal);
        var hasChanges = false;
        foreach (var operation in operations)
        {
            if (operation.IsDestructiveChange) return false;
            switch (operation)
            {
                case CreateTableOperation table when table.Schema is null && table.CheckConstraints.Count == 0 &&
                    table.Columns.All(PlainColumn) && newTables.Add(table.Name):
                    break;
                case AddColumnOperation column when column.Schema is null && column.IsNullable &&
                    column.DefaultValue == null && PlainColumn(column):
                    break;
                case CreateIndexOperation index when index.Schema is null && index.Filter == null &&
                    newTables.Contains(index.Table):
                    break;
                default:
                    return false;
            }
            hasChanges = true;
        }
        return hasChanges;
    }

    private static bool PlainColumn(ColumnOperation column) =>
        column.DefaultValueSql == null && column.ComputedColumnSql == null && !column.IsRowVersion;
}
