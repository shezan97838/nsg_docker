using System;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NSG.Mobile.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class Add_Admin_Password_Reset_Grants : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "admin_password_reset_grants",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    admin_profile_id = table.Column<long>(type: "bigint", nullable: false),
                    token_hash = table.Column<string>(type: "varchar(100)", maxLength: 100, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    expires_at_ist = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    used_at_ist = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    created_at_ist = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    created_by_ip = table.Column<string>(type: "varchar(45)", maxLength: 45, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_admin_password_reset_grants", x => x.id);
                    table.ForeignKey(
                        name: "fk_admin_password_reset_grants_admin_profiles_admin_profile_id",
                        column: x => x.admin_profile_id,
                        principalTable: "admin_profiles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "ix_admin_password_reset_grants_admin_profile_id_used_at_ist",
                table: "admin_password_reset_grants",
                columns: new[] { "admin_profile_id", "used_at_ist" });

            migrationBuilder.CreateIndex(
                name: "ix_admin_password_reset_grants_token_hash",
                table: "admin_password_reset_grants",
                column: "token_hash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "admin_password_reset_grants");
        }
    }
}
