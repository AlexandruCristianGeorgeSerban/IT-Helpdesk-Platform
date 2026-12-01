using IT_Helpdesk_Platform.Models;

namespace IT_Helpdesk_Platform.Repositories.Interfaces
{
    public interface IUserRepository : IRepositoryBase<User>
    {
        Task<List<User>> GetUsersByIdsWithDepartmentAsync(IEnumerable<int> ids);
        Task<User?> GetUserWithProfileDetailsAsync(string email);
    }
}
