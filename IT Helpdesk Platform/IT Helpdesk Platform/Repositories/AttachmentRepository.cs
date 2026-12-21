using IT_Helpdesk_Platform.Models;
using IT_Helpdesk_Platform.Repositories.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace IT_Helpdesk_Platform.Repositories
{
    public class AttachmentRepository : RepositoryBase<Attachment>, IAttachmentRepository
    {
        public AttachmentRepository(HelpdeskContext context) : base(context)
        {
        }

        public async Task<Attachment?> GetAttachmentWithRelationsAsync(int id) =>
            await FindByCondition(a => a.Id == id)
                .Include(a => a.Ticket)
                .Include(a => a.Comment)
                .FirstOrDefaultAsync();
    }
}