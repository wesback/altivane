using AirlineDemo.Deployment;

namespace AirlineDemo.Api.Tests;

public sealed class SqlDeploymentTests
{
    [Fact]
    public void Contained_identity_uses_client_guid_byte_order_and_checks_existing_sid()
    {
        Assert.Equal(
            "IF DATABASE_PRINCIPAL_ID('id-airline-app') IS NULL CREATE USER [id-airline-app] WITH SID=0x11111111222233438444555555555555, TYPE=E; " +
            "IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name=N'id-airline-app' AND sid=0x11111111222233438444555555555555) " +
            "THROW 51000, 'Existing SQL identity SID does not match the managed identity client ID', 1;",
            SqlDeployment.ContainedUserSql("id-airline-app", Guid.Parse("11111111-2222-4333-8444-555555555555")));
    }

    [Theory]
    [InlineData("dbo", "11111111-2222-4333-8444-555555555555")]
    [InlineData("id-airline-app]; DROP USER dbo;--", "11111111-2222-4333-8444-555555555555")]
    [InlineData("id-airline-app", "00000000-0000-0000-0000-000000000000")]
    public void Invalid_identity_is_rejected(string name, string clientId)
    {
        var error = Assert.Throws<ArgumentException>(() =>
            SqlDeployment.ContainedUserSql(name, Guid.Parse(clientId)));
        Assert.Equal("Expected a deployment identity name and nonempty client ID.", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Temporary_insert_is_revoked_after_success_or_migration_failure(bool fail)
    {
        List<string> calls = [];
        Task Execute(string sql) { calls.Add(sql); return Task.CompletedTask; }
        Task Migrate()
        {
            calls.Add("migrate");
            return fail ? Task.FromException(new InvalidOperationException("migration failed")) : Task.CompletedTask;
        }
        if (fail)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SqlDeployment.WithTemporaryInsertAsync(Execute, Migrate));
            Assert.Equal("migration failed", error.Message);
        }
        else
            await SqlDeployment.WithTemporaryInsertAsync(Execute, Migrate);
        Assert.Equal([
            "GRANT INSERT ON SCHEMA::dbo TO [id-airline-migration];",
            "migrate",
            "REVOKE INSERT ON SCHEMA::dbo FROM [id-airline-migration];",
        ], calls);
    }

    [Fact]
    public void Clear_table_sql_validates_schema_and_table_and_uses_truncate_with_delete_fallback()
    {
        Assert.Equal(
            "BEGIN TRY TRUNCATE TABLE [audit].[case_events]; END TRY BEGIN CATCH DELETE FROM [audit].[case_events]; END CATCH;",
            DemoDataReset.ClearTableSql("audit", "case_events"));
        Assert.Equal(
            "BEGIN TRY TRUNCATE TABLE [dbo].[cases]; END TRY BEGIN CATCH DELETE FROM [dbo].[cases]; END CATCH;",
            DemoDataReset.ClearTableSql("dbo", "cases"));
    }

    [Theory]
    [InlineData("source_read_windows", "LeaseId")]
    [InlineData("case_pack_request_windows", "AttemptId")]
    [InlineData("managed_workflow_runs", "RunId")]
    public void Clear_table_sql_preserves_guid_empty_lock_sentinel(string table, string idColumn)
    {
        Assert.Equal(
            $"DELETE FROM [dbo].[{table}] WHERE [{idColumn}] <> '00000000-0000-0000-0000-000000000000';",
            DemoDataReset.ClearTableSql("dbo", table));
    }

    [Theory]
    [InlineData("sys", "tables")]
    [InlineData("dbo", "__EFMigrationsHistory")]
    [InlineData("dbo", "__efmigrationshistory")]
    [InlineData("dbo", "cases]; DROP TABLE dbo.cases;--")]
    [InlineData("dbo", "")]
    public void Clear_table_sql_rejects_disallowed_or_protected_identifiers(string schema, string table)
    {
        Assert.Throws<ArgumentException>(() => DemoDataReset.ClearTableSql(schema, table));
    }

    [Fact]
    public void Select_tables_to_clear_filters_schemas_excludes_migrations_history_and_sorts()
    {
        var selected = DemoDataReset.SelectTablesToClear([
            ("dbo", "cases"),
            ("dbo", "__EFMigrationsHistory"),
            ("audit", "case_events"),
            ("sys", "sysdiagrams"),
            ("dbo", "case_documents"),
        ]);

        Assert.Equal([
            ("audit", "case_events"),
            ("dbo", "case_documents"),
            ("dbo", "cases"),
        ], selected);
    }
}
