using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NSG.Mobile.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class Add_Otp_Invalidation_And_Lock : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "invalidated_at_ist",
                table: "otp_requests",
                type: "datetime(6)",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "is_invalidated",
                table: "otp_requests",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "locked_until_ist",
                table: "otp_requests",
                type: "datetime(6)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "invalidated_at_ist",
                table: "otp_requests");

            migrationBuilder.DropColumn(
                name: "is_invalidated",
                table: "otp_requests");

            migrationBuilder.DropColumn(
                name: "locked_until_ist",
                table: "otp_requests");
        }
    }
}
