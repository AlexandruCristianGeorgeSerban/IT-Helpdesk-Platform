using IT_Helpdesk_Platform.Models;

namespace IT_Helpdesk_Platform.Services.Interfaces
{
    public interface ITicketService
    {
        Task<IEnumerable<Ticket>> GetAllTicketsAsync();
        Task<Ticket?> GetTicketDetailsAsync(int id);
        Task CreateTicketAsync(Ticket ticket, bool isUserSubmission = false, int? targetDepartmentId = null);
        Task UpdateTicketAsync(Ticket ticket);
        Task DeleteTicketAsync(int id);
        bool TicketExists(int id);
        Task<IEnumerable<Ticket>> GetFilteredTicketsAsync(int? requesterId, string? searchString, string? statusFilter, string? priorityFilter);
        Task AddCommentAsync(Comment comment);
        Task AddAttachmentAsync(Attachment attachment);
        Task<Attachment?> GetAttachmentByIdAsync(int id);
        void ValidateAttachments(IEnumerable<IFormFile>? files);
        Task<List<Attachment>> ProcessAttachmentsAsync(int ticketId, IEnumerable<IFormFile> files, int? commentId = null);
        Task<IEnumerable<User>> GetSupportStaffAsync();
        Task<IEnumerable<User>> GetAllUsersAsync();
        Task<int> CalculateAgentWorkloadScoreAsync(int agentId);
        Task<Dictionary<int, int>> GetStaffWorkloadScoresAsync();
        Task<User?> GetLeastLoadedAgentAsync(int? categoryId = null, int? targetDepartmentId = null);
        DateTime CalculateDueDate(string? priority, DateTime createdAt);
        void ApplyStatusTransition(Ticket ticket, string newStatus, string? previousStatus = null, DateTime? previousResolvedAt = null, DateTime? previousClosedAt = null);
    }
}