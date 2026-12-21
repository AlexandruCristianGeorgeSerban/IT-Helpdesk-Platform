using IT_Helpdesk_Platform.Models;

namespace IT_Helpdesk_Platform.Repositories.Interfaces
{
    public interface IAttachmentRepository : IRepositoryBase<Attachment>
    {
        Task<Attachment?> GetAttachmentWithRelationsAsync(int id);
    }
}