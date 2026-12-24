using System.Security.Claims;
using IT_Helpdesk_Platform.Models;
using IT_Helpdesk_Platform.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;

namespace IT_Helpdesk_Platform.Hubs
{
    /// <summary>
    /// SignalR hub delivering real-time ticket comments (isolating internal IT notes) and live toast notifications.
    /// </summary>
    [Authorize]
    public class TicketHub : Hub
    {
        private readonly ITicketService _ticketService;
        private readonly UserManager<User> _userManager;

        public TicketHub(ITicketService ticketService, UserManager<User> userManager)
        {
            _ticketService = ticketService;
            _userManager = userManager;
        }

        public static string PublicGroupName(int ticketId) => $"ticket-{ticketId}-public";
        public static string StaffGroupName(int ticketId) => $"ticket-{ticketId}-staff";
        public static string UserGroupName(int userId) => $"user-{userId}";
        public static string UserToastGroupName(int userId) => $"user-toast-{userId}";
        public const string AdminAlertsGroup = "admin-alerts";
        public const string StaffAlertsGroup = "staff-alerts";

        public override async Task OnConnectedAsync()
        {
            if (int.TryParse(Context.User?.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, UserGroupName(userId));

                var user = await _userManager.FindByIdAsync(userId.ToString());
                if (user?.PushNotificationsEnabled == true)
                {
                    await Groups.AddToGroupAsync(Context.ConnectionId, UserToastGroupName(userId));

                    if (Context.User?.IsInRole("Admin") == true)
                    {
                        await Groups.AddToGroupAsync(Context.ConnectionId, AdminAlertsGroup);
                        await Groups.AddToGroupAsync(Context.ConnectionId, StaffAlertsGroup);
                    }
                    else if (Context.User?.IsInRole("Agent") == true)
                    {
                        await Groups.AddToGroupAsync(Context.ConnectionId, StaffAlertsGroup);
                    }
                }
            }

            await base.OnConnectedAsync();
        }

        public async Task JoinTicketGroup(int ticketId)
        {
            var ticket = await _ticketService.GetTicketDetailsAsync(ticketId);
            if (ticket == null)
            {
                throw new HubException("Ticket not found.");
            }

            bool isStaff = Context.User?.IsInRole("Admin") == true || Context.User?.IsInRole("Agent") == true;
            int.TryParse(Context.User?.FindFirstValue(ClaimTypes.NameIdentifier), out int currentUserId);

            if (!isStaff && ticket.RequesterId != currentUserId)
            {
                throw new HubException("Unauthorized access to ticket discussion group.");
            }

            // Segregate staff and client connections into separate groups so internal notes never leak to clients (NFR-02)
            if (isStaff)
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, StaffGroupName(ticketId));
            }
            else
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, PublicGroupName(ticketId));
            }
        }

        public async Task LeaveTicketGroup(int ticketId)
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, StaffGroupName(ticketId));
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, PublicGroupName(ticketId));
        }
    }
}
