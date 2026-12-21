namespace IT_Helpdesk_Platform.Models
{
    public sealed record StaffMemberOption(
        int Id,
        int DepartmentId,
        string DepartmentName,
        string DisplayName,
        int LoadPoints,
        string LoadTier)
    {
        public string ShortLabel => $"{DisplayName} (Load: {LoadPoints} pts - {LoadTier})";
        public string FullLabel => $"{DisplayName} — {DepartmentName} (Load: {LoadPoints} pts - {LoadTier})";
    }

    public sealed record StaffDepartmentGroup(
        string DepartmentName,
        IReadOnlyList<StaffMemberOption> Members);
}
