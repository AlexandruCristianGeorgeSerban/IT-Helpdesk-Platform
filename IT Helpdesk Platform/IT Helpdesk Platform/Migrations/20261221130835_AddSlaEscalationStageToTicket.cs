using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IT_Helpdesk_Platform.Migrations
{
    /// <inheritdoc />
    public partial class AddSlaEscalationStageToTicket : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "SlaEscalationStage",
                table: "Tickets",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SlaEscalationStage",
                table: "Tickets");
        }
    }
}
