namespace IT_Helpdesk_Platform.Services
{
    /// <summary>
    /// Centralizes explicit category-to-department mapping shared by ML training and agent routing.
    /// </summary>
    public static class DepartmentMappingHelper
    {
        private static readonly Dictionary<string, string> CategoryToDepartmentMap =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ["Hardware"] = "Hardware & Devices",
                ["Gear"] = "Hardware & Devices",
                ["Network"] = "Network Support",
                ["Software"] = "Software & Apps",
                ["Access & Security"] = "System Administration",
                ["Security"] = "System Administration",
                ["Accounts"] = "System Administration",
                ["General Inquiry"] = "IT Support"
            };

        public static string ResolveDepartmentName(string? categoryName, IEnumerable<string> availableDepartments)
        {
            var deptList = availableDepartments.Where(d => !string.IsNullOrWhiteSpace(d)).ToList();
            if (!string.IsNullOrWhiteSpace(categoryName) &&
                CategoryToDepartmentMap.TryGetValue(categoryName.Trim(), out var mappedDept))
            {
                var exactMatch = deptList.FirstOrDefault(d =>
                    string.Equals(d, mappedDept, StringComparison.OrdinalIgnoreCase));
                if (exactMatch != null) return exactMatch;
                return mappedDept;
            }

            if (!string.IsNullOrWhiteSpace(categoryName))
            {
                var partialMatch = deptList.FirstOrDefault(d =>
                    d.Contains(categoryName, StringComparison.OrdinalIgnoreCase) ||
                    categoryName.Contains(d, StringComparison.OrdinalIgnoreCase));
                if (partialMatch != null) return partialMatch;
            }

            return deptList.FirstOrDefault(d => string.Equals(d, "IT Support", StringComparison.OrdinalIgnoreCase))
                   ?? deptList.FirstOrDefault()
                   ?? "IT Support";
        }

        public static bool MatchesCategoryAndDepartment(string? categoryName, string? departmentName)
        {
            if (string.IsNullOrWhiteSpace(categoryName) || string.IsNullOrWhiteSpace(departmentName))
                return false;

            if (CategoryToDepartmentMap.TryGetValue(categoryName.Trim(), out var mappedDept) &&
                string.Equals(mappedDept, departmentName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return departmentName.Contains(categoryName, StringComparison.OrdinalIgnoreCase) ||
                   categoryName.Contains(departmentName, StringComparison.OrdinalIgnoreCase);
        }
    }
}
