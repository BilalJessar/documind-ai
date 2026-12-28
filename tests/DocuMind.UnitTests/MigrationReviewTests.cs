using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace DocuMind.UnitTests;

public class MigrationReviewTests
{
    [Fact]
    public void Only_simple_additions_can_run_without_review()
    {
        var table = new CreateTableOperation { Name = "new_table" };
        var index = new CreateIndexOperation { Table = "new_table" };
        var optional = new AddColumnOperation { Table = "existing", IsNullable = true };
        Assert.True(MigrationReview.IsAdditive([table, index, optional]));
        Assert.False(MigrationReview.IsAdditive([index]));
        Assert.False(MigrationReview.IsAdditive([new AddColumnOperation { IsNullable = false }]));
        Assert.False(MigrationReview.IsAdditive([new AddColumnOperation { IsNullable = true, DefaultValueSql = "now()" }]));
        Assert.False(MigrationReview.IsAdditive([optional, new DropTableOperation()]));
        Assert.False(MigrationReview.IsAdditive([new DropColumnOperation()]));
        Assert.False(MigrationReview.IsAdditive([new AlterColumnOperation()]));
        Assert.False(MigrationReview.IsAdditive([new SqlOperation()]));
        Assert.False(MigrationReview.IsAdditive([]));
    }
}
