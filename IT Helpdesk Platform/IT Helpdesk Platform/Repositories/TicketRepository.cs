using IT_Helpdesk_Platform.Models;
using IT_Helpdesk_Platform.Repositories.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace IT_Helpdesk_Platform.Repositories
{
    public class TicketRepository : RepositoryBase<Ticket>, ITicketRepository
    {
        public TicketRepository(HelpdeskContext context) : base(context) { }

        public IQueryable<Ticket> GetQueryableTicketsWithDetails() =>
            FindAll()
                .AsNoTracking()
                .Include(t => t.AssignedAgent)
                    .ThenInclude(u => u!.Department)
                .Include(t => t.Category)
                .Include(t => t.Requester)
                    .ThenInclude(u => u!.Department)
                .Include(t => t.Attachments)
                .Include(t => t.Comments)
                    .ThenInclude(c => c.User)
                .Include(t => t.Comments)
                    .ThenInclude(c => c.Attachments);

        public async Task<Ticket?> GetTicketByIdAsync(int id) =>
            await GetQueryableTicketsWithDetails().FirstOrDefaultAsync(t => t.Id == id);

        public bool TicketExists(int id) => FindByCondition(t => t.Id == id).Any();

        public async Task DeleteTicketWithRelationsAsync(int id)
        {
            _context.ChangeTracker.Clear();

            var ticket = await _context.Tickets
                .Include(t => t.Comments)
                    .ThenInclude(c => c.Attachments)
                .Include(t => t.Attachments)
                .FirstOrDefaultAsync(t => t.Id == id);

            if (ticket != null)
            {
                _context.Tickets.Remove(ticket);
                await _context.SaveChangesAsync();
            }
        }
    }
}