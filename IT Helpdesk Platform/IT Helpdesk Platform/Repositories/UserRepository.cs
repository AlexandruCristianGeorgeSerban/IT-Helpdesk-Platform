using IT_Helpdesk_Platform.Models;
using IT_Helpdesk_Platform.Repositories.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace IT_Helpdesk_Platform.Repositories
{
    public class UserRepository : RepositoryBase<User>, IUserRepository
    {
        public UserRepository(HelpdeskContext context) : base(context) { }

        public async Task<List<User>> GetUsersByIdsWithDepartmentAsync(IEnumerable<int> ids)
        {
            var idList = ids.Distinct().ToList();
            return await FindByCondition(u => idList.Contains(u.Id))
                .Include(u => u.Department)
                .ToListAsync();
        }

        public async Task<User?> GetUserWithProfileDetailsAsync(string email)
        {
            return await FindByCondition(u => u.Email == email)
                .Include(u => u.Department)
                .Include(u => u.SubmittedTickets)
                .Include(u => u.AssignedTickets)
                .FirstOrDefaultAsync();
        }
    }
}
