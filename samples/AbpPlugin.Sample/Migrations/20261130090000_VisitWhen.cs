#if SAMPLE_MORE
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AbpPlugin.Sample.Migrations
{
    /// <summary>Built only with -p:SampleMore=true: a migration a later version adds, which an update taken by itself waits on.</summary>
    [DbContext(typeof(SampleDb))]
    [Migration("20261130090000_VisitWhen")]
    public partial class VisitWhen : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.AddColumn<System.DateTime>(name: "When", schema: "plg_acme__abp_sample", table: "visits", type: "timestamp with time zone", nullable: true);

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            migrationBuilder.DropColumn(name: "When", schema: "plg_acme__abp_sample", table: "visits");
    }
}
#endif
