using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Verdure.Mcp.Infrastructure.Data;

namespace Verdure.Mcp.Server.Migrations;

[DbContext(typeof(McpDbContext))]
[Migration("20261230160000_AccountImageQuota")]
public sealed class AccountImageQuota : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE image_quota_usage (
            operation_id text PRIMARY KEY,
            account_id text NOT NULL,
            usage_day date NOT NULL,
            state text NOT NULL CHECK (state IN ('reserved','started','succeeded','failed','unknown')),
            created_at timestamptz NOT NULL DEFAULT now()
        );
        CREATE INDEX ix_image_quota_account_day ON image_quota_usage(account_id,usage_day)
            WHERE state <> 'failed';
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE image_quota_usage");
}
