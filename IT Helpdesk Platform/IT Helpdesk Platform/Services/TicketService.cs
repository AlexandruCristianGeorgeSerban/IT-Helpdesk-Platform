using IT_Helpdesk_Platform.Models;
using IT_Helpdesk_Platform.Repositories.Interfaces;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace IT_Helpdesk_Platform.Services
{
    public class TicketService : Interfaces.ITicketService
    {
        public static readonly HashSet<string> AllowedAttachmentExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".gif", ".webp", ".pdf", ".txt", ".log", ".csv", ".docx", ".xlsx"
        };

        public static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".gif", ".webp"
        };

        public const long MaxAttachmentSizeBytes = 10 * 1024 * 1024; // 10 MB

        private readonly IRepositoryWrapper _wrapper;
        private readonly UserManager<User> _userManager;
        private readonly IWebHostEnvironment _env;

        public TicketService(IRepositoryWrapper wrapper, UserManager<User> userManager, IWebHostEnvironment env)
        {
            _wrapper = wrapper;
            _userManager = userManager;
            _env = env;
        }

        public static bool IsImageFile(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return false;
            return ImageExtensions.Contains(Path.GetExtension(fileName));
        }

        public static string? ResolveAttachmentPhysicalPath(string? storedFilePath, IWebHostEnvironment env)
        {
            if (string.IsNullOrWhiteSpace(storedFilePath)) return null;

            var fileName = Path.GetFileName(storedFilePath.Replace('\\', '/'));
            if (string.IsNullOrWhiteSpace(fileName)) return null;

            var privateDir = Path.GetFullPath(Path.Combine(env.ContentRootPath, "App_Data", "uploads", "tickets"));
            var privateCandidate = Path.GetFullPath(Path.Combine(privateDir, fileName));
            if (privateCandidate.StartsWith(privateDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(privateCandidate))
            {
                return privateCandidate;
            }

            // Legacy fallback for files previously stored under wwwroot/uploads/tickets
            var webRoot = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
            var legacyDir = Path.GetFullPath(Path.Combine(webRoot, "uploads", "tickets"));
            var legacyCandidate = Path.GetFullPath(Path.Combine(legacyDir, fileName));
            if (legacyCandidate.StartsWith(legacyDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(legacyCandidate))
            {
                return legacyCandidate;
            }

            return null;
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
                if (wasResolvedOrClosed)
                {
                    ticket.SlaEscalationStage = 0;
                }
            }
        }

        /// <summary>
        /// Resets persisted SLA escalation stage when a ticket's DueDate is recalculated into a safer window.
        /// </summary>
        public static void ResetSlaStageIfSafe(Ticket ticket, double approachingThresholdHours = 4.0)
        {
            var now = DateTime.UtcNow;
            if (!ticket.DueDate.HasValue || ticket.DueDate.Value >= now.AddHours(approachingThresholdHours))
            {
                ticket.SlaEscalationStage = 0;
            }
            else if (ticket.DueDate.Value >= now && ticket.SlaEscalationStage > 1)
            {
                ticket.SlaEscalationStage = 1;
            }
        }

        /// <summary>
        /// Builds the unified SignalR payload used by ReceiveTicketUpdate across ViewTicket and Admin Details.
        /// </summary>
        public static object BuildLiveTicketUpdatePayload(Ticket ticket, string? assignedAgentName = null)
        {
            bool isResolved = string.Equals(ticket.Status, "Resolved", StringComparison.OrdinalIgnoreCase);
            bool isClosed = string.Equals(ticket.Status, "Closed", StringComparison.OrdinalIgnoreCase);
            bool isLocked = isResolved || isClosed;
            var slaBadge = SlaStatusHelper.GetBadgeInfo(ticket);

            string resolvedAgentName = assignedAgentName
                ?? (ticket.AssignedAgent != null
                    ? $"{ticket.AssignedAgent.FirstName} {ticket.AssignedAgent.LastName}".Trim()
                    : "Unassigned");

            return new
            {
                ticketId = ticket.Id,
                status = ticket.Status,
                priority = ticket.Priority,
                dueDateFormatted = ticket.DueDate?.ToString("MMM dd, yyyy, HH:mm"),
                dueDateShort = ticket.DueDate?.ToString("MMM dd, yyyy HH:mm"),
                slaBadge,
                assignedAgentId = ticket.AssignedAgentId,
                assignedAgentName = string.IsNullOrWhiteSpace(resolvedAgentName) ? "Unassigned" : resolvedAgentName,
                isLocked,
                isResolved,
                resolvedAtFormatted = ticket.ResolvedAt?.ToString("MMM dd, yyyy, HH:mm"),
                closedAtFormatted = ticket.ClosedAt?.ToString("MMM dd, yyyy, HH:mm"),
                satisfactionRating = ticket.SatisfactionRating,
                feedbackComment = ticket.FeedbackComment
            };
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

        public async Task DeleteTicketAsync(int id)
        {
            var ticket = await _wrapper.Ticket.GetTicketByIdAsync(id);
            if (ticket != null)
            {
                var attachments = (ticket.Attachments ?? Enumerable.Empty<Attachment>())
                    .Concat((ticket.Comments ?? Enumerable.Empty<Comment>()).SelectMany(c => c.Attachments ?? Enumerable.Empty<Attachment>()))
                    .ToList();

                foreach (var attachment in attachments)
                {
                    var physicalPath = ResolveAttachmentPhysicalPath(attachment.FilePath, _env);
                    if (physicalPath != null && File.Exists(physicalPath))
                    {
                        File.Delete(physicalPath);
                    }
                }
            }

            await _wrapper.Ticket.DeleteTicketWithRelationsAsync(id);
        }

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

        public async Task<Attachment?> GetAttachmentByIdAsync(int id) =>
            await _wrapper.Attachment.GetAttachmentWithRelationsAsync(id);

        public void ValidateAttachments(IEnumerable<IFormFile>? files)
        {
            if (files == null) return;

            foreach (var file in files)
            {
                if (file == null || file.Length == 0) continue;

                if (file.Length > MaxAttachmentSizeBytes)
                {
                    throw new InvalidOperationException($"File '{Path.GetFileName(file.FileName)}' exceeds the maximum allowed size of 10 MB.");
                }

                var ext = Path.GetExtension(file.FileName);
                if (string.IsNullOrWhiteSpace(ext) || !AllowedAttachmentExtensions.Contains(ext))
                {
                    throw new InvalidOperationException($"File type '{ext}' is not allowed. Supported formats: JPG, JPEG, PNG, GIF, WEBP, PDF, TXT, LOG, CSV, DOCX, XLSX.");
                }
            }
        }

        public async Task<List<Attachment>> ProcessAttachmentsAsync(int ticketId, IEnumerable<IFormFile> files, int? commentId = null)
        {
            var createdAttachments = new List<Attachment>();
            if (files == null) return createdAttachments;

            var nonEmptyFiles = files.Where(f => f != null && f.Length > 0).ToList();
            if (!nonEmptyFiles.Any()) return createdAttachments;

            // Validate every file before writing any to disk
            ValidateAttachments(nonEmptyFiles);

            string uploadFolder = Path.Combine(_env.ContentRootPath, "App_Data", "uploads", "tickets");
            if (!Directory.Exists(uploadFolder)) Directory.CreateDirectory(uploadFolder);

            foreach (var file in nonEmptyFiles)
            {
                string safeOriginalName = Path.GetFileName(file.FileName);
                string uniqueFileName = $"{Guid.NewGuid()}_{safeOriginalName}";
                string filePath = Path.Combine(uploadFolder, uniqueFileName);

                using (var fileStream = new FileStream(filePath, FileMode.Create))
                {
                    await file.CopyToAsync(fileStream);
                }

                var attachment = new Attachment
                {
                    FileName = safeOriginalName,
                    FilePath = uniqueFileName,
                    TicketId = ticketId,
                    CommentId = commentId,
                    CreatedAt = DateTime.UtcNow
                };

                _wrapper.Attachment.Create(attachment);
                createdAttachments.Add(attachment);
            }

            await _wrapper.SaveAsync();
            return createdAttachments;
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
