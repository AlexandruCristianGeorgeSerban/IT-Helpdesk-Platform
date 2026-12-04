using IT_Helpdesk_Platform.Models;
using IT_Helpdesk_Platform.Repositories.Interfaces;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace IT_Helpdesk_Platform.Services
{
    public class TicketService : Interfaces.ITicketService
    {
        private readonly IRepositoryWrapper _wrapper;
        private readonly UserManager<User> _userManager;

        public TicketService(IRepositoryWrapper wrapper, UserManager<User> userManager)
        {
            _wrapper = wrapper;
            _userManager = userManager;
        }

        public async Task<IEnumerable<Ticket>> GetAllTicketsAsync() =>
            await _wrapper.Ticket.GetQueryableTicketsWithDetails()
                .OrderByDescending(t => t.CreatedAt)
                .ToListAsync();

        public async Task<Ticket?> GetTicketDetailsAsync(int id) =>
            await _wrapper.Ticket.GetTicketByIdAsync(id);

        public DateTime CalculateDueDate(string? priority, DateTime createdAt) =>
            CalculateDueDateStatic(priority, createdAt);

        public void ApplyStatusTransition(Ticket ticket, string newStatus, string? previousStatus = null, DateTime? previousResolvedAt = null, DateTime? previousClosedAt = null)
        {
            ApplyStatusTransitionStatic(ticket, newStatus, previousStatus, previousResolvedAt, previousClosedAt);
        }

        public static void ApplyStatusTransitionStatic(Ticket ticket, string newStatus, string? previousStatus = null, DateTime? previousResolvedAt = null, DateTime? previousClosedAt = null)
        {
            ticket.Status = newStatus;
            var now = DateTime.UtcNow;

            bool isResolved = string.Equals(newStatus, "Resolved", StringComparison.OrdinalIgnoreCase);
            bool isClosed = string.Equals(newStatus, "Closed", StringComparison.OrdinalIgnoreCase);
            bool wasResolvedOrClosed = string.Equals(previousStatus, "Resolved", StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(previousStatus, "Closed", StringComparison.OrdinalIgnoreCase);

            if (isResolved)
            {
                ticket.ResolvedAt = (wasResolvedOrClosed && previousResolvedAt.HasValue) ? previousResolvedAt : now;
                ticket.ClosedAt = null;
            }
            else if (isClosed)
            {
                // Preserve ResolvedAt only if the ticket was already resolved prior to closing;
                // closing an unresolved ticket directly must never stamp it as resolved.
                ticket.ResolvedAt = (wasResolvedOrClosed && previousResolvedAt.HasValue) ? previousResolvedAt : null;
                ticket.ClosedAt = (string.Equals(previousStatus, "Closed", StringComparison.OrdinalIgnoreCase) && previousClosedAt.HasValue)
                    ? previousClosedAt
                    : now;
            }
            else
            {
                // Reopened to Open / In Progress -> reset resolution & closure timestamps
                ticket.ResolvedAt = null;
                ticket.ClosedAt = null;
            }
        }

        public static DateTime CalculateDueDateStatic(string? priority, DateTime createdAt) =>
            (priority ?? "").ToLower() switch
            {
                "critical" => createdAt.AddHours(4),
                "high" => createdAt.AddHours(24),
                "medium" => createdAt.AddDays(3),
                "low" => createdAt.AddDays(7),
                _ => createdAt.AddDays(3)
            };

        public async Task CreateTicketAsync(Ticket ticket, bool isUserSubmission = false, int? targetDepartmentId = null)
        {
            var baseTime = ticket.CreatedAt == default ? DateTime.UtcNow : ticket.CreatedAt;
            ticket.CreatedAt = baseTime;
            ticket.DueDate = CalculateDueDateStatic(ticket.Priority, baseTime);

            // Smart Agent Routing: auto-assign ticket to least-loaded agent if unassigned
            if (ticket.AssignedAgentId == null || ticket.AssignedAgentId == 0)
            {
                var leastLoadedAgent = await GetLeastLoadedAgentAsync(ticket.CategoryId, targetDepartmentId);
                if (leastLoadedAgent != null)
                {
                    ticket.AssignedAgentId = leastLoadedAgent.Id;
                }
            }

            _wrapper.Ticket.Create(ticket);
            await _wrapper.SaveAsync();
        }

        public async Task UpdateTicketAsync(Ticket ticket)
        {
            _wrapper.Ticket.Update(ticket);
            await _wrapper.SaveAsync();
        }

        public async Task DeleteTicketAsync(int id) =>
            await _wrapper.Ticket.DeleteTicketWithRelationsAsync(id);

        public bool TicketExists(int id) => _wrapper.Ticket.TicketExists(id);

        public async Task<IEnumerable<Ticket>> GetFilteredTicketsAsync(int? requesterId, string? searchString, string? statusFilter, string? priorityFilter)
        {
            var query = _wrapper.Ticket.GetQueryableTicketsWithDetails();

            if (requesterId.HasValue) query = query.Where(t => t.RequesterId == requesterId.Value);

            if (!string.IsNullOrEmpty(searchString))
            {
                if (int.TryParse(searchString, out int searchId))
                    query = query.Where(t => t.Id == searchId
                                          || t.Title!.Contains(searchString)
                                          || t.Description!.Contains(searchString));
                else
                    query = query.Where(t => t.Title!.Contains(searchString)
                                          || t.Description!.Contains(searchString));
            }

            if (!string.IsNullOrEmpty(statusFilter) && statusFilter != "All") query = query.Where(t => t.Status == statusFilter);
            if (!string.IsNullOrEmpty(priorityFilter) && priorityFilter != "All") query = query.Where(t => t.Priority == priorityFilter);

            return await query.OrderByDescending(t => t.CreatedAt).ToListAsync();
        }

        public async Task AddCommentAsync(Comment comment)
        {
            _wrapper.Comment.Create(comment);
            await _wrapper.SaveAsync();
        }

        public async Task AddAttachmentAsync(Attachment attachment)
        {
            _wrapper.Attachment.Create(attachment);
            await _wrapper.SaveAsync();
        }

        public async Task<List<string>> ProcessAttachmentsAsync(int ticketId, IEnumerable<IFormFile> files, int? commentId = null)
        {
            var uploadedFilePaths = new List<string>();
            if (files == null || !files.Any()) return uploadedFilePaths;

            string uploadFolder = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "uploads", "tickets");
            if (!Directory.Exists(uploadFolder)) Directory.CreateDirectory(uploadFolder);

            foreach (var file in files)
            {
                if (file.Length > 0)
                {
                    string uniqueFileName = Guid.NewGuid().ToString() + "_" + Path.GetFileName(file.FileName);
                    string filePath = Path.Combine(uploadFolder, uniqueFileName);

                    using (var fileStream = new FileStream(filePath, FileMode.Create))
                    {
                        await file.CopyToAsync(fileStream);
                    }

                    var attachment = new Attachment
                    {
                        FileName = file.FileName,
                        FilePath = "/uploads/tickets/" + uniqueFileName,
                        TicketId = ticketId,
                        CommentId = commentId,
                        CreatedAt = DateTime.UtcNow
                    };

                    _wrapper.Attachment.Create(attachment);
                    uploadedFilePaths.Add(attachment.FilePath);
                }
            }
            await _wrapper.SaveAsync();
            return uploadedFilePaths;
        }

        public async Task<IEnumerable<User>> GetSupportStaffAsync()
        {
            var admins = await _userManager.GetUsersInRoleAsync("Admin");
            var agents = await _userManager.GetUsersInRoleAsync("Agent");
            var staffIds = admins.Concat(agents).Select(u => u.Id).Distinct().ToList();

            return await _wrapper.User.GetUsersByIdsWithDepartmentAsync(staffIds);
        }

        public async Task<IEnumerable<User>> GetAllUsersAsync()
        {
            return await _userManager.Users.ToListAsync();
        }

        public async Task<int> CalculateAgentWorkloadScoreAsync(int agentId)
        {
            var activeTickets = await _wrapper.Ticket
                .FindByCondition(t => t.AssignedAgentId == agentId &&
                                      t.Status != null &&
                                      t.Status.ToLower() != "resolved" &&
                                      t.Status.ToLower() != "closed")
                .Select(t => t.Priority)
                .ToListAsync();

            return activeTickets.Sum(GetPriorityWeight);
        }

        public async Task<Dictionary<int, int>> GetStaffWorkloadScoresAsync()
        {
            var staff = await GetSupportStaffAsync();
            var scores = new Dictionary<int, int>();

            var activeTickets = await _wrapper.Ticket
                .FindByCondition(t => t.AssignedAgentId.HasValue &&
                                      t.Status != null &&
                                      t.Status.ToLower() != "resolved" &&
                                      t.Status.ToLower() != "closed")
                .Select(t => new { AgentId = t.AssignedAgentId!.Value, Priority = t.Priority ?? "" })
                .ToListAsync();

            var groupedScores = activeTickets
                .GroupBy(t => t.AgentId)
                .ToDictionary(
                    g => g.Key,
                    g => g.Sum(t => GetPriorityWeight(t.Priority))
                );

            foreach (var member in staff)
            {
                scores[member.Id] = groupedScores.GetValueOrDefault(member.Id, 0);
            }

            return scores;
        }

        public async Task<User?> GetLeastLoadedAgentAsync(int? categoryId = null, int? targetDepartmentId = null)
        {
            var allStaff = (await GetSupportStaffAsync()).ToList();

            // Automatically assign exclusively to Support Agents (Role == "Agent"), never to Administrators
            var agents = allStaff.Where(u => string.Equals(u.Role, "Agent", StringComparison.OrdinalIgnoreCase)).ToList();
            if (!agents.Any())
            {
                agents = allStaff;
            }
            if (!agents.Any()) return null;

            var workloads = await GetStaffWorkloadScoresAsync();

            if (targetDepartmentId.HasValue && targetDepartmentId.Value > 0)
            {
                var departmentStaff = agents
                    .Where(u => u.DepartmentId == targetDepartmentId.Value)
                    .ToList();

                if (departmentStaff.Any())
                {
                    return departmentStaff
                        .OrderBy(u => workloads.GetValueOrDefault(u.Id, 0))
                        .ThenBy(u => u.Id)
                        .First();
                }
            }

            if (categoryId.HasValue && categoryId.Value > 0)
            {
                var category = await _wrapper.Category.FindByCondition(c => c.Id == categoryId.Value).FirstOrDefaultAsync();
                if (category?.Name != null)
                {
                    var matchingStaff = agents.Where(u =>
                        u.Department != null &&
                        DepartmentMappingHelper.MatchesCategoryAndDepartment(category.Name, u.Department.Name)
                    ).ToList();

                    if (matchingStaff.Any())
                    {
                        return matchingStaff
                            .OrderBy(u => workloads.GetValueOrDefault(u.Id, 0))
                            .ThenBy(u => u.Id)
                            .First();
                    }
                }
            }

            return agents
                .OrderBy(u => workloads.GetValueOrDefault(u.Id, 0))
                .ThenBy(u => u.Id)
                .First();
        }

        private static int GetPriorityWeight(string? priority) =>
            (priority ?? "").ToLower() switch
            {
                "critical" => 4,
                "high" => 3,
                "medium" => 2,
                "low" => 1,
                _ => 1
            };
    }
}
